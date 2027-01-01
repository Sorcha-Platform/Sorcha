// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Models;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.Validator.Core.Validators;
using Sorcha.ServiceClients.Register;

namespace Sorcha.Peer.Service.Replication;

/// <summary>
/// Finalizes replicated dockets by verifying integrity and persisting them
/// to the Register Service via IRegisterServiceClient.WriteDocketAsync.
/// </summary>
public class DocketFinalizationService
{
    private readonly ILogger<DocketFinalizationService> _logger;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ValidatorKeyCache _validatorKeyCache;
    private readonly RegisterCache _registerCache;
    private readonly ICryptoModule _cryptoModule;
    private readonly DocketHasher _docketHasher;
    private readonly ISystemRegisterSyncVerifier? _systemRegisterVerifier;
    private readonly ConcurrentDictionary<string, DocketFinalizationRecord> _records = new();
    private readonly ConsensusSignatureVerifier _signatureVerifier;

    public DocketFinalizationService(
        ILogger<DocketFinalizationService> logger,
        IServiceScopeFactory scopeFactory,
        ValidatorKeyCache validatorKeyCache,
        RegisterCache registerCache,
        ICryptoModule cryptoModule,
        DocketHasher docketHasher,
        ISystemRegisterSyncVerifier? systemRegisterVerifier = null)
    {
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _validatorKeyCache = validatorKeyCache ?? throw new ArgumentNullException(nameof(validatorKeyCache));
        _registerCache = registerCache ?? throw new ArgumentNullException(nameof(registerCache));
        _cryptoModule = cryptoModule ?? throw new ArgumentNullException(nameof(cryptoModule));
        _docketHasher = docketHasher ?? throw new ArgumentNullException(nameof(docketHasher));
        _systemRegisterVerifier = systemRegisterVerifier;
        _signatureVerifier = new ConsensusSignatureVerifier(_cryptoModule);
    }

    /// <summary>
    /// Removes finalized records older than the specified retention period.
    /// Called periodically to prevent unbounded memory growth.
    /// </summary>
    public int EvictOldRecords(TimeSpan retention)
    {
        var cutoff = DateTimeOffset.UtcNow - retention;
        var keysToRemove = _records
            .Where(r => r.Value.Status == FinalizationStatus.Finalized && r.Value.FinalizedAt < cutoff)
            .Select(r => r.Key)
            .ToList();

        foreach (var key in keysToRemove)
            _records.TryRemove(key, out _);

        return keysToRemove.Count;
    }

    /// <summary>
    /// Finalizes a cached docket: verifies chain integrity, recomputes hash,
    /// and persists to Register Service.
    /// </summary>
    /// <param name="registerId">Register ID</param>
    /// <param name="docket">Cached docket from replication</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The finalization record</returns>
    public async Task<DocketFinalizationRecord> FinalizeAsync(
        string registerId,
        CachedDocket docket,
        CancellationToken cancellationToken = default)
    {
        // Evict stale finalized records to prevent unbounded memory growth
        if (_records.Count > 1000)
            EvictOldRecords(TimeSpan.FromHours(24));

        var recordKey = $"{registerId}:{docket.Version}";

        // Check if already finalized (idempotent)
        if (_records.TryGetValue(recordKey, out var existing) &&
            existing.Status == FinalizationStatus.Finalized)
        {
            _logger.LogDebug(
                "Docket {DocketNumber} for register {RegisterId} already finalized, skipping",
                docket.Version, registerId);
            return existing;
        }

        var record = new DocketFinalizationRecord
        {
            RegisterId = registerId,
            DocketNumber = docket.Version,
            DocketHash = docket.DocketHash,
            AttemptedAt = DateTimeOffset.UtcNow
        };

        _records[recordKey] = record;

        try
        {
            // Step 0: System register genesis trust verification (Feature 099)
            // For system register genesis dockets only, verify the genesis transaction
            // signature against the trusted public key from the genesis file.
            if (docket.Version == 0 && _systemRegisterVerifier?.IsSystemRegister(registerId) == true)
            {
                var trusted = await _systemRegisterVerifier.VerifySystemRegisterGenesisAsync(
                    registerId, docket, cancellationToken);
                if (!trusted)
                {
                    record.Status = FinalizationStatus.Rejected;
                    record.ErrorMessage = "System register genesis rejected: signature does not match trusted genesis";
                    _logger.LogError(
                        "System register genesis docket rejected for register {RegisterId}: " +
                        "genesis signature does not match trusted public key",
                        registerId);
                    return record;
                }
            }

            // Step 1: Ensure validator key is cached (extract from genesis if needed)
            await EnsureValidatorKeyCachedAsync(registerId, cancellationToken);

            // Fail if validator key could not be resolved (except for genesis dockets)
            if (!_validatorKeyCache.HasKey(registerId) && docket.Version != 0)
            {
                record.Status = FinalizationStatus.Rejected;
                record.ErrorMessage = "Cannot verify: validator key not available";
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} rejected: validator key not available",
                    docket.Version, registerId);
                return record;
            }

            // Step 2: Verify chain integrity (PreviousHash linkage)
            if (!VerifyChainIntegrity(registerId, docket))
            {
                record.Status = FinalizationStatus.Rejected;
                record.ErrorMessage = "Chain integrity check failed: PreviousHash mismatch";
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} rejected: chain integrity failure",
                    docket.Version, registerId);
                return record;
            }

            // Step 3: Recompute and verify docket hash
            if (!VerifyDocketHash(registerId, docket))
            {
                record.Status = FinalizationStatus.Rejected;
                record.ErrorMessage = "Docket hash verification failed: computed hash does not match";
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} rejected: hash mismatch",
                    docket.Version, registerId);
                return record;
            }

            // Step 4: Verify proposer signature cryptographically
            if (!await VerifyProposerSignatureAsync(registerId, docket, cancellationToken))
            {
                record.Status = FinalizationStatus.Rejected;
                record.ErrorMessage = "Proposer signature verification failed";
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} rejected: signature verification failed",
                    docket.Version, registerId);
                return record;
            }

            // Step 5: Build DocketModel and persist to Register Service (scoped client)
            var docketModel = BuildDocketModel(registerId, docket);
            await using var scope = _scopeFactory.CreateAsyncScope();
            var registerClient = scope.ServiceProvider.GetRequiredService<IRegisterServiceClient>();
            var written = await registerClient.WriteDocketAsync(docketModel, cancellationToken);

            if (written)
            {
                record.Status = FinalizationStatus.Finalized;
                record.FinalizedAt = DateTimeOffset.UtcNow;
                // SEC-016 PR 11b: a roster change sealed in this docket governs the next one.
                TryAdvanceRosterFromDocket(registerId, docket);
                _logger.LogInformation(
                    "Docket {DocketNumber} for register {RegisterId} finalized successfully",
                    docket.Version, registerId);
            }
            else
            {
                record.Status = FinalizationStatus.Rejected;
                record.ErrorMessage = "Register Service refused the docket write";
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} rejected by Register Service",
                    docket.Version, registerId);
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // Duplicate write — treat as success (idempotent)
            record.Status = FinalizationStatus.Finalized;
            record.FinalizedAt = DateTimeOffset.UtcNow;
            TryAdvanceRosterFromDocket(registerId, docket);
            _logger.LogDebug(
                "Docket {DocketNumber} for register {RegisterId} already exists in Register Service (idempotent)",
                docket.Version, registerId);
        }
        catch (Exception ex)
        {
            record.Status = FinalizationStatus.Rejected;
            record.ErrorMessage = $"Finalization error: {ex.Message}";
            _logger.LogError(ex,
                "Error finalizing docket {DocketNumber} for register {RegisterId}",
                docket.Version, registerId);
        }

        return record;
    }

    /// <summary>
    /// Gets a finalization record by register ID and docket number.
    /// </summary>
    public DocketFinalizationRecord? GetRecord(string registerId, long docketNumber)
    {
        var key = $"{registerId}:{docketNumber}";
        _records.TryGetValue(key, out var record);
        return record;
    }

    /// <summary>
    /// Gets all finalization records for a register.
    /// </summary>
    public IReadOnlyList<DocketFinalizationRecord> GetRecordsForRegister(string registerId)
    {
        return _records
            .Where(r => r.Value.RegisterId == registerId)
            .Select(r => r.Value)
            .OrderBy(r => r.DocketNumber)
            .ToList()
            .AsReadOnly();
    }

    /// <summary>
    /// Gets the total count of finalization records.
    /// </summary>
    public int RecordCount => _records.Count;

    private async Task EnsureValidatorKeyCachedAsync(string registerId, CancellationToken cancellationToken)
    {
        if (_validatorKeyCache.HasKey(registerId))
            return;

        // Strategy 1: Extract validator roster from genesis control transaction payload in cache.
        // The genesis docket's transactions contain a Control transaction whose payload
        // is a Base64Url-encoded RegisterControlRecord with a validators field.
        var cacheEntry = _registerCache.Get(registerId);
        var genesisDocket = cacheEntry?.GetDocket(0);

        if (genesisDocket != null)
        {
            _logger.LogDebug(
                "Strategy 1 (cached genesis docket) attempt for register {RegisterId}: docket 0 present, Data.Length={Length}",
                registerId, genesisDocket.Data?.Length ?? 0);

            if (TryExtractValidatorRosterFromDocket(registerId, genesisDocket))
                return;

            // Fall back to legacy ProposerSignature extraction for pre-086 registers
            if (genesisDocket.Data is { } genesisData)
            {
                _validatorKeyCache.ExtractFromGenesisDocket(registerId, genesisData);
                if (_validatorKeyCache.HasKey(registerId))
                    return;
            }

            _logger.LogDebug(
                "Strategy 1 did not yield a validator roster for register {RegisterId}; falling through to Register Service",
                registerId);
        }
        else
        {
            _logger.LogDebug(
                "Strategy 1 skipped for register {RegisterId}: no cached genesis docket",
                registerId);
        }

        // Strategy 2: Read genesis transaction from Register Service (for locally-owned registers
        // AND for replicated registers whose genesis has already been finalised locally).
        await TryExtractValidatorRosterFromRegisterServiceAsync(registerId, cancellationToken);
    }

    /// <summary>
    /// Reads the genesis docket + transactions from the local Register Service and attempts to extract
    /// a validator roster from the Control transaction's payload. Instrumented so each fall-through
    /// condition is logged — the round-trip shape of replicated Control transactions (camelCase JSON
    /// in → Mongo (MongoTransactionDocument binary) → TransactionModel JSON out) can drop fields
    /// silently, and this log is the single source of truth for which step failed.
    /// </summary>
    private async Task TryExtractValidatorRosterFromRegisterServiceAsync(
        string registerId,
        CancellationToken cancellationToken)
    {
        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var registerClient = scope.ServiceProvider.GetRequiredService<IRegisterServiceClient>();

            var genesis = await registerClient.ReadDocketAsync(registerId, 0, cancellationToken);

            if (genesis is null)
            {
                _logger.LogWarning(
                    "Strategy 2 fell through for register {RegisterId}: Register Service ReadDocketAsync(0) returned null — docket 0 has not been finalised locally yet",
                    registerId);
                return;
            }

            if (genesis.Transactions is null || genesis.Transactions.Count == 0)
            {
                _logger.LogWarning(
                    "Strategy 2 fell through for register {RegisterId}: genesis docket has no transaction stubs (Transactions null or empty)",
                    registerId);
                return;
            }

            int txIndex = -1;
            foreach (var txStub in genesis.Transactions)
            {
                txIndex++;

                var tx = await registerClient.GetTransactionAsync(
                    registerId, txStub.TxId, cancellationToken);

                if (tx is null)
                {
                    _logger.LogWarning(
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: GetTransactionAsync returned null",
                        txIndex, txStub.TxId, registerId);
                    continue;
                }

                if (tx.MetaData is null)
                {
                    _logger.LogWarning(
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: MetaData is null — " +
                        "likely a round-trip shape failure (camelCase wire → Mongo → TransactionModel deserialise lost MetaData). " +
                        "SenderWallet='{Sender}', PayloadCount={PayloadCount}",
                        txIndex, tx.TxId, registerId, tx.SenderWallet, tx.PayloadCount);
                    continue;
                }

                if (tx.MetaData.TransactionType != TransactionType.Control)
                {
                    _logger.LogDebug(
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: skipped — TransactionType={Type} (not Control)",
                        txIndex, tx.TxId, registerId, tx.MetaData.TransactionType);
                    continue;
                }

                if (tx.Payloads is null || tx.Payloads.Length == 0)
                {
                    _logger.LogWarning(
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: Control tx has no payloads (Payloads {State})",
                        txIndex, tx.TxId, registerId, tx.Payloads is null ? "null" : "empty");
                    continue;
                }

                var payloadData = tx.Payloads[0].Data;
                if (string.IsNullOrEmpty(payloadData))
                {
                    _logger.LogWarning(
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: Control tx Payloads[0].Data is empty",
                        txIndex, tx.TxId, registerId);
                    continue;
                }

                byte[] controlRecordBytes;
                try
                {
                    controlRecordBytes = DecodeBase64Url(payloadData);
                }
                catch (FormatException ex)
                {
                    _logger.LogWarning(ex,
                        "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: Base64Url decode of Payloads[0].Data failed (length={Length})",
                        txIndex, tx.TxId, registerId, payloadData.Length);
                    continue;
                }

                if (_validatorKeyCache.ExtractFromControlRecord(registerId, controlRecordBytes))
                {
                    _logger.LogInformation(
                        "Strategy 2 succeeded for register {RegisterId}: extracted validator roster from Control tx {TxId} (tx index {Index})",
                        registerId, tx.TxId, txIndex);
                    return;
                }

                _logger.LogWarning(
                    "Strategy 2 tx[{Index}] ({TxId}) for register {RegisterId}: ExtractFromControlRecord returned false — " +
                    "payload decoded to {ByteCount} bytes but did not contain a valid validators roster",
                    txIndex, tx.TxId, registerId, controlRecordBytes.Length);
            }

            _logger.LogWarning(
                "Strategy 2 fell through for register {RegisterId}: iterated {Count} genesis transaction(s), none yielded a validator roster (see per-tx diagnostics above)",
                registerId, genesis.Transactions.Count);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex,
                "Strategy 2 errored for register {RegisterId}: {Message}",
                registerId, ex.Message);
        }
    }

    /// <summary>
    /// Attempts to extract the validator roster from a cached genesis docket's transaction data.
    /// Parses the genesis transactions to find the Control transaction and its RegisterControlRecord payload.
    /// </summary>
    private bool TryExtractValidatorRosterFromDocket(string registerId, CachedDocket genesisDocket)
    {
        // CachedDocket.Data is JSON-serialised Sorcha.Register.Models.Docket which carries
        // only TransactionIds (no inline transactions). Look up the Control transaction
        // via the register cache instead — that's where full TransactionModel JSON lands
        // after RegisterReplicationService pulls transactions in parallel with the docket.
        var controlTx = GenesisControlTransactionLookup.TryFindControl(
            registerId, genesisDocket, _registerCache, _logger);
        if (controlTx is null)
        {
            _logger.LogDebug(
                "No cached Control transaction yet for register {RegisterId} genesis docket — " +
                "Strategy 1 cannot extract roster, falling through",
                registerId);
            return false;
        }

        if (controlTx.Payloads is null || controlTx.Payloads.Length == 0)
        {
            _logger.LogDebug(
                "Cached Control transaction {TxId} for register {RegisterId} has no payloads — falling through",
                controlTx.TxId, registerId);
            return false;
        }

        foreach (var payload in controlTx.Payloads)
        {
            if (string.IsNullOrEmpty(payload.Data)) continue;

            byte[] controlRecordBytes;
            try
            {
                controlRecordBytes = DecodeBase64Url(payload.Data);
            }
            catch (FormatException)
            {
                continue; // Try next payload
            }

            if (_validatorKeyCache.ExtractFromControlRecord(registerId, controlRecordBytes))
            {
                _logger.LogInformation(
                    "Extracted validator roster from cached genesis Control transaction for register {RegisterId}",
                    registerId);
                return true;
            }
        }

        return false;
    }

    private bool VerifyChainIntegrity(string registerId, CachedDocket docket)
    {
        // Genesis docket has no previous hash
        if (docket.Version == 0)
        {
            return docket.PreviousHash == null || docket.PreviousHash == string.Empty;
        }

        // For non-genesis dockets, verify PreviousHash matches the preceding docket's hash
        var cacheEntry = _registerCache.Get(registerId);
        var previousDocket = cacheEntry?.GetDocket(docket.Version - 1);

        if (previousDocket == null)
        {
            _logger.LogWarning(
                "Cannot verify chain integrity for docket {DocketNumber} in register {RegisterId}: " +
                "previous docket {PreviousDocketNumber} not in cache",
                docket.Version, registerId, docket.Version - 1);
            // If we don't have the previous docket, we can't verify — allow it through
            // with a warning (the Register Service will do its own validation)
            return true;
        }

        if (!string.Equals(docket.PreviousHash, previousDocket.DocketHash, StringComparison.OrdinalIgnoreCase))
        {
            _logger.LogWarning(
                "Chain break at docket {DocketNumber} in register {RegisterId}: " +
                "PreviousHash={PreviousHash} but preceding docket hash={ExpectedHash}",
                docket.Version, registerId, docket.PreviousHash, previousDocket.DocketHash);
            return false;
        }

        return true;
    }

    private bool VerifyDocketHash(string registerId, CachedDocket docket)
    {
        // Deserialize the docket data to extract fields needed for hash computation
        try
        {
            using var doc = JsonDocument.Parse(docket.Data);
            var root = doc.RootElement;

            var merkleRoot = GetStringProperty(root, "MerkleRoot", "merkleRoot") ?? string.Empty;

            // If MerkleRoot is missing (not carried through DocketModel serialization),
            // we cannot recompute the hash. Skip verification — the Register Service
            // will validate when the docket is written via WriteDocketAsync.
            if (string.IsNullOrEmpty(merkleRoot))
            {
                _logger.LogDebug(
                    "Skipping hash verification for docket {DocketNumber} in register {RegisterId}: MerkleRoot not available in relay data",
                    docket.Version, registerId);
                return true;
            }

            var timestamp = GetTimestampProperty(root, "CreatedAt", "createdAt");

            if (timestamp == null)
            {
                _logger.LogWarning(
                    "Cannot verify docket hash for docket {DocketNumber} in register {RegisterId}: " +
                    "missing CreatedAt timestamp in docket data",
                    docket.Version, registerId);
                // Allow through — Register Service will validate
                return true;
            }

            // Use DocketHasher for deterministic hash verification
            var verified = _docketHasher.VerifyDocketHash(
                registerId,
                docket.Version,
                docket.PreviousHash,
                merkleRoot,
                timestamp.Value,
                docket.DocketHash);

            if (!verified)
            {
                _logger.LogWarning(
                    "Docket hash mismatch for docket {DocketNumber} in register {RegisterId}: " +
                    "expected={ExpectedHash}",
                    docket.Version, registerId, docket.DocketHash);
            }

            return verified;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "Failed to parse docket data for hash verification (docket {DocketNumber}, register {RegisterId})",
                docket.Version, registerId);
            // Allow through — Register Service will validate
            return true;
        }
    }

    private async Task<bool> VerifyProposerSignatureAsync(
        string registerId,
        CachedDocket docket,
        CancellationToken cancellationToken)
    {
        try
        {
            using var doc = JsonDocument.Parse(docket.Data);
            var root = doc.RootElement;

            if ((!root.TryGetProperty("ProposerSignature", out var sigElement) &&
                 !root.TryGetProperty("proposerSignature", out sigElement))
                || sigElement.ValueKind != JsonValueKind.Object)
            {
                // ProposerSignature is not carried through DocketModel serialization
                // (the Register Service API docket response doesn't include it).
                // For relay-synced dockets, skip signature verification — the Register
                // Service validates integrity when the docket is written via WriteDocketAsync.
                _logger.LogDebug(
                    "Skipping signature verification for docket {DocketNumber} in register {RegisterId}: ProposerSignature not available in relay data",
                    docket.Version, registerId);
                return true;
            }

            // Extract signature fields
            byte[]? publicKeyBytes = null;
            byte[]? signatureBytes = null;
            string? algorithm = null;

            // SEC-016 PR 11b: the LEDGER shape (DocketModel/DocketHeader.ProposerSignature, a LedgerSignature
            // with `signature` in base64url) is ENFORCED: the signature must verify, under an enabled
            // algorithm, by an Active sorcha:docket-signing key on the register's roster, under the algorithm
            // the roster records — ConsensusSignatureVerifier, the rule the Validator applies. PR 10 carried it
            // unenforced because GenesisManager signed docket 0 with the system wallet's PRIMARY key; PR 11b
            // moves that to the docket-signing key. A master-era Peer (which demands SignatureValue) would
            // refuse this shape, so Peers upgrade before validators start emitting it.
            var isLedgerShape =
                (sigElement.TryGetProperty("Signature", out _) || sigElement.TryGetProperty("signature", out _))
                && !sigElement.TryGetProperty("SignatureValue", out _)
                && !sigElement.TryGetProperty("signatureValue", out _);
            if (isLedgerShape)
            {
                return await VerifyLedgerProposerSignatureAsync(registerId, docket, sigElement, cancellationToken);
            }

            if (sigElement.TryGetProperty("PublicKey", out var pkElement) ||
                sigElement.TryGetProperty("publicKey", out pkElement))
            {
                publicKeyBytes = pkElement.GetBytesFromBase64();
            }

            if (sigElement.TryGetProperty("SignatureValue", out var svElement) ||
                sigElement.TryGetProperty("signatureValue", out svElement))
            {
                signatureBytes = svElement.GetBytesFromBase64();
            }

            if (sigElement.TryGetProperty("Algorithm", out var algElement) ||
                sigElement.TryGetProperty("algorithm", out algElement))
            {
                algorithm = algElement.GetString();
            }

            if (publicKeyBytes == null || signatureBytes == null || string.IsNullOrEmpty(algorithm))
            {
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} has incomplete ProposerSignature " +
                    "(PublicKey: {HasPK}, SignatureValue: {HasSV}, Algorithm: {HasAlg})",
                    docket.Version, registerId,
                    publicKeyBytes != null, signatureBytes != null, algorithm);
                return false;
            }

            // Parse the algorithm to get the WalletNetworks byte
            if (!AlgorithmMapper.TryParseAlgorithm(algorithm, out var network))
            {
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId} has unsupported algorithm: {Algorithm}",
                    docket.Version, registerId, algorithm);
                return false;
            }

            // Verify the signer is in the authorized validator roster (FR-008)
            if (_validatorKeyCache.HasKey(registerId) &&
                !_validatorKeyCache.IsAuthorizedSigner(registerId, publicKeyBytes))
            {
                _logger.LogWarning(
                    "Docket {DocketNumber} for register {RegisterId}: proposer public key is not in the authorized validator roster",
                    docket.Version, registerId);
                return false;
            }

            // Recompute the docket hash bytes for verification
            // DocketHash is a hex string; the Wallet Service signs Convert.FromHexString(hex) with isPreHashed,
            // so verification must use the same raw bytes.
            var hashBytes = Convert.FromHexString(docket.DocketHash);

            // Cryptographically verify the signature
            var status = await _cryptoModule.VerifyAsync(
                signatureBytes, hashBytes, (byte)network, publicKeyBytes, cancellationToken);

            if (status == CryptoStatus.Success)
            {
                return true;
            }

            _logger.LogWarning(
                "Docket {DocketNumber} for register {RegisterId}: cryptographic signature verification failed (status: {Status})",
                docket.Version, registerId, status);
            return false;
        }
        catch (JsonException ex)
        {
            _logger.LogWarning(ex,
                "Failed to parse docket data for signature verification (docket {DocketNumber}, register {RegisterId})",
                docket.Version, registerId);
            return true; // Allow through — Register Service will validate
        }
    }

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// SEC-016 PR 11b: the ledger-shaped proposer signature, verified with <see cref="ConsensusSignatureVerifier"/>
    /// against the roster as it stood before this docket. A key not on the cached roster gets one refresh from
    /// the chain this node already holds before it is refused — a roster change sealed in an earlier docket
    /// must not stall replication of the dockets its new validator proposes.
    /// </summary>
    private async Task<bool> VerifyLedgerProposerSignatureAsync(
        string registerId, CachedDocket docket, JsonElement sigElement, CancellationToken cancellationToken)
    {
        LedgerSignature? signature;
        try
        {
            signature = sigElement.Deserialize<LedgerSignature>(CaseInsensitiveJson);
        }
        catch (JsonException)
        {
            signature = null;
        }

        if (signature is null
            || !GovernanceKeyMatcher.TryDecode(signature.PublicKey, out var publicKey)
            || !GovernanceKeyMatcher.TryDecode(signature.Signature, out var signatureBytes))
        {
            _logger.LogWarning(
                "Docket {DocketNumber} for register {RegisterId} has a malformed ledger-shaped proposer signature",
                docket.Version, registerId);
            return false;
        }

        var digest = ConsensusSignatureVerifier.DocketDigest(docket.DocketHash);
        var result = await _signatureVerifier.VerifyAsync(
            signature.Algorithm, publicKey, signatureBytes, digest,
            _validatorKeyCache.GetRoster(registerId)?.RosterEntries, cancellationToken);

        if (result.Verdict is ConsensusSignatureVerdict.NotOnRoster or ConsensusSignatureVerdict.NoRoster
            && (TryRefreshRosterFromChain(registerId, docket.Version)
                || await TryRefreshRosterFromRegisterAsync(registerId, docket.Version, cancellationToken)))
        {
            result = await _signatureVerifier.VerifyAsync(
                signature.Algorithm, publicKey, signatureBytes, digest,
                _validatorKeyCache.GetRoster(registerId)?.RosterEntries, cancellationToken);
        }

        if (!result.IsValid)
        {
            _logger.LogWarning(
                "Docket {DocketNumber} for register {RegisterId}: proposer signature refused ({Verdict}: {Reason})",
                docket.Version, registerId, result.Verdict, result.Reason);
        }

        return result.IsValid;
    }

    /// <summary>
    /// Rebuilds the cached roster from the latest roster-bearing control transaction in the cached dockets
    /// BEFORE <paramref name="beforeVersion"/> that this Peer has FINALIZED (for the genesis docket, docket 0
    /// itself — it carries the register's first roster). True when a roster was found.
    /// </summary>
    /// <remarks>
    /// Only finalized dockets count: dockets enter the cache before they are checked, so a relay could
    /// otherwise send a refused docket whose control transaction adds its own key and then a docket signed by
    /// that key, and the refresh would adopt the forged roster (SEC-016 PR 11b review).
    /// </remarks>
    private bool TryRefreshRosterFromChain(string registerId, long beforeVersion)
    {
        var entry = _registerCache.Get(registerId);
        if (entry is null)
            return false;

        var candidates = entry.GetDocketsFromVersion(0)
            .Where(d => beforeVersion == 0
                ? d.Version == 0
                : d.Version < beforeVersion && GetRecord(registerId, d.Version)?.Status == FinalizationStatus.Finalized)
            .OrderByDescending(d => d.Version);

        foreach (var candidate in candidates)
        {
            if (TryAdvanceRosterFromDocket(registerId, candidate))
                return true;
        }

        return false;
    }

    /// <summary>
    /// Reads the roster from the LOCAL Register — the chain this node has already finalized — as the latest
    /// roster-bearing control transaction sealed in a docket before <paramref name="beforeVersion"/>. Covers a
    /// restarted Peer, whose key cache was rebuilt from genesis alone and whose register cache no longer holds
    /// the docket that changed the roster. True when a roster was found and cached.
    /// </summary>
    /// <remarks>
    /// Ordered by docket number only: two roster changes in ONE docket are not ordered here (the last one read
    /// wins). Pages through the governance history, capped at <see cref="MaxControlHistoryPages"/> pages.
    /// </remarks>
    private async Task<bool> TryRefreshRosterFromRegisterAsync(
        string registerId, long beforeVersion, CancellationToken cancellationToken)
    {
        if (beforeVersion == 0)
            return false;

        try
        {
            await using var scope = _scopeFactory.CreateAsyncScope();
            var registerClient = scope.ServiceProvider.GetRequiredService<IRegisterServiceClient>();

            RegisterControlRecord? latest = null;
            ulong latestDocket = 0;
            for (var page = 1; page <= MaxControlHistoryPages; page++)
            {
                var history = await registerClient.GetControlTransactionsAsync(
                    registerId, page, ControlHistoryPageSize, cancellationToken);
                if (history?.Transactions is not { Count: > 0 } transactions)
                    break;

                foreach (var tx in transactions)
                {
                    if (tx.DocketNumber is not { } sealedIn || (long)sealedIn >= beforeVersion)
                        continue;
                    if (latest is not null && sealedIn < latestDocket)
                        continue;

                    foreach (var payload in tx.Payloads ?? [])
                    {
                        if (string.IsNullOrEmpty(payload.Data))
                            continue;

                        byte[] bytes;
                        try
                        {
                            bytes = DecodeBase64Url(payload.Data);
                        }
                        catch (FormatException)
                        {
                            continue;
                        }

                        if (RegisterControlPayloadReader.TryRead(bytes) is { Validators.Validators.Count: > 0 } record)
                        {
                            latest = record;
                            latestDocket = sealedIn;
                        }
                    }
                }

                if (transactions.Count < ControlHistoryPageSize)
                    break;
            }

            if (latest is null || !_validatorKeyCache.ExtractFromControlRecord(registerId, latest))
                return false;

            _logger.LogInformation(
                "Validator roster for register {RegisterId} read from the local Register (sealed in docket {DocketNumber})",
                registerId, latestDocket);
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex,
                "Could not read the validator roster for register {RegisterId} from the local Register", registerId);
            return false;
        }
    }

    private const int ControlHistoryPageSize = 100;
    private const int MaxControlHistoryPages = 50;

    /// <summary>
    /// When <paramref name="docket"/> carries a roster-bearing control transaction, caches that roster (the last
    /// one in the docket wins). It applies to the dockets AFTER this one.
    /// </summary>
    private bool TryAdvanceRosterFromDocket(string registerId, CachedDocket docket)
    {
        RegisterControlRecord? latest = null;
        foreach (var control in GenesisControlTransactionLookup.FindControls(registerId, docket, _registerCache, _logger))
        {
            foreach (var payload in control.Payloads ?? [])
            {
                if (string.IsNullOrEmpty(payload.Data))
                    continue;

                byte[] bytes;
                try
                {
                    bytes = DecodeBase64Url(payload.Data);
                }
                catch (FormatException)
                {
                    continue;
                }

                if (RegisterControlPayloadReader.TryRead(bytes) is { Validators.Validators.Count: > 0 } record)
                    latest = record;
            }
        }

        if (latest is null)
            return false;

        var advanced = _validatorKeyCache.ExtractFromControlRecord(registerId, latest);
        if (advanced)
        {
            _logger.LogInformation(
                "Validator roster for register {RegisterId} advanced from docket {DocketNumber} (roster version {Version})",
                registerId, docket.Version, latest.Validators!.Version);
        }

        return advanced;
    }

    private DocketModel BuildDocketModel(string registerId, CachedDocket docket)
    {
        // Extract proposer validator ID and other metadata from docket data
        var proposerValidatorId = "unknown";
        var merkleRoot = string.Empty;
        string? docketId = null;
        Sorcha.Register.Models.LedgerSignature? proposerSignature = null;

        try
        {
            using var doc = JsonDocument.Parse(docket.Data);
            var root = doc.RootElement;

            proposerValidatorId = GetStringProperty(root, "ProposerValidatorId", "proposerValidatorId")
                                  ?? "unknown";
            merkleRoot = GetStringProperty(root, "MerkleRoot", "merkleRoot") ?? string.Empty;
            docketId = GetStringProperty(root, "DocketId", "docketId");
            // SEC-016 PR 10: carry the proposer signature onto the replica's docket so it stays
            // re-verifiable there. Only the ledger shape (LedgerSignature) is carried.
            if ((root.TryGetProperty("ProposerSignature", out var proposerElement)
                 || root.TryGetProperty("proposerSignature", out proposerElement))
                && proposerElement.ValueKind == JsonValueKind.Object)
            {
                var carried = proposerElement.Deserialize<Sorcha.Register.Models.LedgerSignature>(
                    CaseInsensitiveJson);
                if (carried is { Algorithm.Length: > 0, PublicKey.Length: > 0, Signature.Length: > 0 })
                    proposerSignature = carried;
            }
        }
        catch (JsonException)
        {
            _logger.LogWarning(
                "Failed to extract metadata from docket data for docket {DocketNumber} in register {RegisterId}",
                docket.Version, registerId);
        }

        // Use DocketId from the docket data if available, fall back to the DocketHash (unique and deterministic)
        docketId ??= docket.DocketHash;

        // Hydrate full TransactionModel objects from the register cache
        var cacheEntry = _registerCache.Get(registerId);
        var transactions = docket.TransactionIds.Select(txId =>
        {
            var cachedTx = cacheEntry?.GetTransaction(txId);
            if (cachedTx != null)
            {
                // Deserialize the full transaction from cached data
                try
                {
                    // Bytes were serialised using RegisterSerializationOptions.Canonical
                    // (camelCase). Deserialising with default options is case-sensitive
                    // so fields like SenderWallet silently default to empty, which wipes
                    // the transaction's signature and participant routing downstream.
                    var txModel = JsonSerializer.Deserialize<Sorcha.Register.Models.TransactionModel>(
                        cachedTx.Data,
                        Sorcha.Register.Models.RegisterSerializationOptions.Canonical);
                    if (txModel != null)
                    {
                        txModel.RegisterId = registerId;
                        txModel.TxId = txId;
                        return txModel;
                    }
                }
                catch (JsonException ex)
                {
                    _logger.LogWarning(ex,
                        "Failed to deserialize cached transaction {TxId} for register {RegisterId}",
                        txId, registerId);
                }
            }

            // Fall back to minimal transaction if not in cache or deserialization failed
            return new Sorcha.Register.Models.TransactionModel
            {
                RegisterId = registerId,
                TxId = txId
            };
        }).ToList();

        return new DocketModel
        {
            DocketId = docketId,
            RegisterId = registerId,
            DocketNumber = docket.Version,
            PreviousHash = docket.PreviousHash,
            DocketHash = docket.DocketHash,
            CreatedAt = docket.CreatedAt,
            Transactions = transactions,
            ProposerValidatorId = proposerValidatorId,
            MerkleRoot = merkleRoot,
            ProposerSignature = proposerSignature,
            // SEC-016 PR 10d: the Register verifies a replicated docket's signer identity as history and
            // records the verdict; it never refuses one (that would stall replication at this height).
            ReplicatedFromPeer = true
        };
    }

    private static string? GetStringProperty(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var prop))
            {
                return prop.GetString();
            }
        }
        return null;
    }

    private static DateTimeOffset? GetTimestampProperty(JsonElement element, params string[] propertyNames)
    {
        foreach (var name in propertyNames)
        {
            if (element.TryGetProperty(name, out var prop))
            {
                if (prop.ValueKind == JsonValueKind.String &&
                    DateTimeOffset.TryParse(prop.GetString(), out var dto))
                {
                    return dto;
                }
                if (prop.ValueKind == JsonValueKind.Number)
                {
                    return DateTimeOffset.FromUnixTimeMilliseconds(prop.GetInt64());
                }
            }
        }
        return null;
    }

    /// <summary>
    /// Decodes a Base64Url-encoded string to bytes.
    /// Handles the URL-safe alphabet (- instead of +, _ instead of /) and missing padding.
    /// </summary>
    private static byte[] DecodeBase64Url(string base64Url)
    {
        var s = base64Url.Replace('-', '+').Replace('_', '/');
        switch (s.Length % 4)
        {
            case 2: s += "=="; break;
            case 3: s += "="; break;
        }
        return Convert.FromBase64String(s);
    }
}
