// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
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
    // SEC-016 PR 11b review: no longer consulted — the roster comes only from the local Register's sealed history.
    // Kept in the constructor so DI and callers are unchanged; ValidatorKeyCache is a deletion candidate.
    private readonly ValidatorKeyCache _validatorKeyCache;
    private readonly RegisterCache _registerCache;
    private readonly ICryptoModule _cryptoModule;
    private readonly DocketHasher _docketHasher;
    private readonly ISystemRegisterSyncVerifier? _systemRegisterVerifier;
    private readonly ConcurrentDictionary<string, DocketFinalizationRecord> _records = new();
    private readonly ConsensusSignatureVerifier _signatureVerifier;
    private readonly MerkleTree _merkleTree = new(new Sorcha.Cryptography.Core.HashProvider());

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
    /// Finalizes a cached docket and persists it to the local Register Service.
    /// </summary>
    /// <remarks>
    /// <para>
    /// SEC-016 PR 11b (adversarial review). The Register never refuses a REPLICATED write (its signer-identity gate
    /// records and accepts), so this is the only gate a relay's dockets pass. Every check fails closed; a refused
    /// docket is retried on the next sync pass. In order:
    /// </para>
    /// <list type="number">
    ///   <item>System-register genesis against the trusted genesis (Feature 099).</item>
    ///   <item>The header parses and carries its Merkle root, creation time and a LEDGER-shaped proposer signature.
    ///   The legacy <c>RegisterSignature</c> shape is refused; there is no pre-PR 10 ledger to stay compatible with
    ///   (SEC-016 ends in a re-genesis — design §4.1).</item>
    ///   <item>Chain: docket N−1 is in the LOCAL Register and its hash is this docket's previous hash.</item>
    ///   <item>The docket hash recomputes from the header.</item>
    ///   <item>Content: every listed transaction is held, and the leaves rebuilt from them reproduce the Merkle root;
    ///   a control transaction's payload data hashes to its payload hash. Only these verified transactions are
    ///   written — never an id-only stub.</item>
    ///   <item>Proposer: <see cref="ConsensusSignatureVerifier"/> against the roster AS OF docket N−1, read from the
    ///   local Register's sealed history (docket 0: the local Register's sealed genesis if it holds one, else the
    ///   docket's own bound control transaction — trust on first use). Nothing here keeps a mutable "current"
    ///   roster, so no refused docket can move it.</item>
    /// </list>
    /// </remarks>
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

        // Idempotent for THE SAME docket. A different docket at a height already finalized is a conflict, not a
        // success (the record used to be keyed by height alone, so any re-send read as finalized).
        if (_records.TryGetValue(recordKey, out var existing) &&
            existing.Status == FinalizationStatus.Finalized)
        {
            if (string.Equals(existing.DocketHash, docket.DocketHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.LogDebug(
                    "Docket {DocketNumber} for register {RegisterId} already finalized, skipping",
                    docket.Version, registerId);
                return existing;
            }

            return EvictConflict(registerId, docket, existing.DocketHash, existing);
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
            await using var scope = _scopeFactory.CreateAsyncScope();
            var registerClient = scope.ServiceProvider.GetRequiredService<IRegisterServiceClient>();

            // A docket the local Register already holds at this height: the same one is idempotent; a different
            // one is a conflict, evicted and reported as the held height (review F4: refusing it failed every
            // sync pass, because the cache keeps offering it). The real client returns null on an error as on a
            // 404, so a failed read falls through to full verification — a held height then fails its write.
            if (await registerClient.ReadDocketAsync(registerId, docket.Version, cancellationToken) is { } held)
            {
                if (!string.Equals(held.DocketHash, docket.DocketHash, StringComparison.OrdinalIgnoreCase))
                    return EvictConflict(registerId, docket, held.DocketHash, record);

                record.Status = FinalizationStatus.Finalized;
                record.FinalizedAt = DateTimeOffset.UtcNow;
                return record;
            }

            // Step 0: System register genesis trust verification (Feature 099)
            if (docket.Version == 0 && _systemRegisterVerifier?.IsSystemRegister(registerId) == true)
            {
                var trusted = await _systemRegisterVerifier.VerifySystemRegisterGenesisAsync(
                    registerId, docket, cancellationToken);
                if (!trusted)
                    return Reject(record, "System register genesis rejected: signature does not match trusted genesis");
            }

            // Step 1: the header, with nothing optional.
            if (!TryReadHeader(docket, out var header, out var headerError))
                return Reject(record, headerError);

            // Step 2: chain — docket N-1 must be held by the LOCAL Register.
            var chainError = await VerifyChainAsync(registerId, docket, registerClient, cancellationToken);
            if (chainError is not null)
                return Reject(record, chainError);

            // Step 3: the docket hash.
            if (!_docketHasher.VerifyDocketHash(
                    registerId, docket.Version, docket.PreviousHash, header.MerkleRoot, header.CreatedAt, docket.DocketHash))
                return Reject(record, "Docket hash verification failed: computed hash does not match");

            // Step 4: content bound to the Merkle root.
            var bound = BindTransactions(registerId, docket, header.MerkleRoot, out var contentError);
            if (bound is null)
                return Reject(record, contentError!);

            // Step 5: the proposer, against the roster as of docket N-1.
            var proposerError = await VerifyProposerAsync(
                registerId, docket, header.ProposerSignature, bound, registerClient, cancellationToken);
            if (proposerError is not null)
                return Reject(record, proposerError);

            // Step 6: persist exactly what was verified.
            var written = await registerClient.WriteDocketAsync(
                BuildDocketModel(registerId, docket, header, bound), cancellationToken);

            if (written)
            {
                record.Status = FinalizationStatus.Finalized;
                record.FinalizedAt = DateTimeOffset.UtcNow;
                AdvanceRosterState(registerId, docket.Version, bound);
                _logger.LogInformation(
                    "Docket {DocketNumber} for register {RegisterId} finalized successfully",
                    docket.Version, registerId);
            }
            else
            {
                return Reject(record, "Register Service refused the docket write");
            }
        }
        catch (HttpRequestException ex) when (ex.StatusCode == System.Net.HttpStatusCode.Conflict)
        {
            // Duplicate write — treat as success (idempotent)
            record.Status = FinalizationStatus.Finalized;
            record.FinalizedAt = DateTimeOffset.UtcNow;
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
    /// A different docket at a height already finalized: a security event. The offered docket is evicted from the
    /// cache (so the sync pass stops re-offering it) and never written; the record reports the height as the
    /// finalized docket already held, so <c>FinalizeAndRecordAsync</c> proceeds to the next height.
    /// </summary>
    private DocketFinalizationRecord EvictConflict(
        string registerId, CachedDocket offered, string heldHash, DocketFinalizationRecord record)
    {
        _logger.LogWarning(
            "SECURITY: conflicting docket {OfferedHash} offered at finalized height {DocketNumber} of register {RegisterId} " +
            "(held: {HeldHash}); evicted, not written",
            offered.DocketHash, offered.Version, registerId, heldHash);

        _registerCache.Get(registerId)?.TryRemoveDocket(offered.Version, offered.DocketHash);

        var finalized = new DocketFinalizationRecord
        {
            RegisterId = registerId,
            DocketNumber = offered.Version,
            DocketHash = heldHash,
            AttemptedAt = record.AttemptedAt,
            Status = FinalizationStatus.Finalized,
            FinalizedAt = record.FinalizedAt ?? DateTimeOffset.UtcNow,
            ErrorMessage = $"A conflicting docket {offered.DocketHash} was offered at this finalized height and evicted"
        };
        _records[$"{registerId}:{offered.Version}"] = finalized;
        return finalized;
    }

    private DocketFinalizationRecord Reject(DocketFinalizationRecord record, string reason)
    {
        record.Status = FinalizationStatus.Rejected;
        record.ErrorMessage = reason;
        _logger.LogWarning(
            "Docket {DocketNumber} for register {RegisterId} rejected: {Reason}",
            record.DocketNumber, record.RegisterId, reason);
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

    /// <summary>The fields of a replicated docket header this Peer checks and writes.</summary>
    private sealed record DocketHeaderFields(
        string MerkleRoot,
        DateTimeOffset CreatedAt,
        LedgerSignature ProposerSignature,
        string ProposerValidatorId,
        string? DocketId);

    private static readonly JsonSerializerOptions CaseInsensitiveJson = new() { PropertyNameCaseInsensitive = true };

    /// <summary>
    /// Reads the header. Fails closed on unparseable data, a missing Merkle root or creation time, a missing
    /// proposer signature, or the legacy <c>RegisterSignature</c> shape (<c>signatureValue</c>) — which used to be
    /// routed to a check that accepted any roster key of any purpose, and checked nothing when no key was cached.
    /// </summary>
    private static bool TryReadHeader(CachedDocket docket, out DocketHeaderFields header, out string error)
    {
        header = null!;
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(docket.Data);
        }
        catch (JsonException)
        {
            error = "Docket data is not valid JSON";
            return false;
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                error = "Docket data is not a JSON object";
                return false;
            }

            var merkleRoot = GetStringProperty(root, "MerkleRoot", "merkleRoot");
            if (string.IsNullOrWhiteSpace(merkleRoot))
            {
                error = "Docket carries no Merkle root";
                return false;
            }

            if (GetTimestampProperty(root, "CreatedAt", "createdAt") is not { } createdAt)
            {
                error = "Docket carries no creation time";
                return false;
            }

            if ((!root.TryGetProperty("ProposerSignature", out var sig) && !root.TryGetProperty("proposerSignature", out sig))
                || sig.ValueKind != JsonValueKind.Object)
            {
                error = "Proposer signature verification failed: the docket carries no proposer signature";
                return false;
            }

            if (sig.TryGetProperty("SignatureValue", out _) || sig.TryGetProperty("signatureValue", out _))
            {
                error = "Proposer signature verification failed: the legacy RegisterSignature shape is not accepted";
                return false;
            }

            LedgerSignature? ledger;
            try
            {
                ledger = sig.Deserialize<LedgerSignature>(CaseInsensitiveJson);
            }
            catch (JsonException)
            {
                ledger = null;
            }

            if (ledger is not { Algorithm.Length: > 0, PublicKey.Length: > 0, Signature.Length: > 0 })
            {
                error = "Proposer signature verification failed: the proposer signature is incomplete";
                return false;
            }

            header = new DocketHeaderFields(
                merkleRoot,
                createdAt,
                ledger,
                GetStringProperty(root, "ProposerValidatorId", "proposerValidatorId") ?? "unknown",
                GetStringProperty(root, "DocketId", "docketId"));
            error = string.Empty;
            return true;
        }
    }

    /// <summary>
    /// Docket 0 has no predecessor. Docket N must follow docket N−1 AS THE LOCAL REGISTER HOLDS IT — not the cache,
    /// which a relay can overwrite. A predecessor this node does not hold is a refusal (retried next pass), never a
    /// pass.
    /// </summary>
    private async Task<string?> VerifyChainAsync(
        string registerId, CachedDocket docket, IRegisterServiceClient registerClient, CancellationToken ct)
    {
        if (docket.Version == 0)
        {
            return string.IsNullOrEmpty(docket.PreviousHash)
                ? null
                : "Chain integrity check failed: a genesis docket names a previous hash";
        }

        var previous = await registerClient.ReadDocketAsync(registerId, docket.Version - 1, ct);
        if (previous is null)
            return $"Chain integrity check failed: docket {docket.Version - 1} is not yet held by the local Register";

        return string.Equals(docket.PreviousHash, previous.DocketHash, StringComparison.OrdinalIgnoreCase)
            ? null
            : "Chain integrity check failed: PreviousHash mismatch";
    }

    /// <summary>
    /// Binds the cached transactions to what the proposer signed: each listed transaction must be held, the leaves
    /// <c>(TxId, Payloads[0].Hash, TimeStamp)</c> rebuilt from them in the docket's order must reproduce its Merkle
    /// root (the Register's <c>DocketMerkleCommitment</c> rule), and a control transaction's payload data must hash
    /// to its payload hash — the leaf commits to the hash, not the data. Null, with the reason, otherwise.
    /// </summary>
    /// <remarks>
    /// Only control payloads are re-hashed: they are plaintext and they are what a roster is read from. Other
    /// payloads may be encrypted (the hash is over the plaintext), so the Peer cannot bind their data; their
    /// id, payload hash and timestamp are bound by the root.
    /// </remarks>
    private List<TransactionModel>? BindTransactions(
        string registerId, CachedDocket docket, string merkleRoot, out string? error)
    {
        var entry = _registerCache.Get(registerId);
        var transactions = new List<TransactionModel>(docket.TransactionIds.Count);
        var leaves = new List<string>(docket.TransactionIds.Count);

        foreach (var txId in docket.TransactionIds)
        {
            var cached = entry?.GetTransaction(txId);
            if (cached?.Data is not { Length: > 0 })
            {
                error = $"Transaction {txId} of this docket is not held yet";
                return null;
            }

            TransactionModel? tx;
            try
            {
                tx = JsonSerializer.Deserialize<TransactionModel>(cached.Data, RegisterSerializationOptions.Canonical);
            }
            catch (JsonException)
            {
                tx = null;
            }

            if (tx is null)
            {
                error = $"Transaction {txId} of this docket is not readable";
                return null;
            }

            tx.RegisterId = registerId;
            tx.TxId = txId;

            // Review F1: a leaf commits to Payloads[0].Hash ALONE, so a transaction must carry exactly one payload
            // — a second one would be unbound content a relay could append.
            if (tx.Payloads is not { Length: 1 } || tx.PayloadCount != 1)
            {
                error = $"Transaction {txId} carries {tx.Payloads?.Length ?? 0} payload(s) (PayloadCount {tx.PayloadCount}); exactly one is required";
                return null;
            }

            var payloadHash = tx.Payloads[0].Hash ?? string.Empty;
            leaves.Add(_docketHasher.ComputeTransactionHash(txId, payloadHash, new DateTimeOffset(tx.TimeStamp, TimeSpan.Zero)));

            // Review F2: EVERY payload is re-hashed, not only those labelled Control — the label is outside the
            // leaf, and whether a transaction carries a roster is read from this bound content.
            if (!PayloadIsBound(tx.Payloads[0]))
            {
                error = $"Transaction {txId}: its payload data does not hash to its payload hash";
                return null;
            }

            transactions.Add(tx);
        }

        // The Validator orders two rosters sealed in one docket by its store's order, which this node cannot
        // reproduce; refuse rather than guess which one is in force.
        if (transactions.Count(t => ValidatorRosterResolution.TryReadRoster(t) is not null) > 1)
        {
            error = "The docket carries more than one roster; their order is ambiguous";
            return null;
        }

        var recomputed = _merkleTree.ComputeMerkleRoot(leaves);
        if (!string.Equals(recomputed, merkleRoot, StringComparison.OrdinalIgnoreCase))
        {
            error = "Merkle root verification failed: the held transactions do not reproduce the docket's Merkle root";
            return null;
        }

        error = null;
        return transactions;
    }

    /// <summary>The Validator's payload-hash rule (<c>ValidationEngine.ValidatePayloadHash</c>, unconditional and fatal
    /// on every transaction): SHA-256 of the payload JSON re-serialised compactly with relaxed escaping. The
    /// projection stores <c>Data = base64url(raw payload JSON)</c> and <c>Hash = PayloadHash</c>, encrypted payloads
    /// included (the envelope is the JSON the Validator hashed), so every validator-sealed transaction satisfies it.</summary>
    private static readonly JsonSerializerOptions PayloadHashOptions = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    private static bool PayloadIsBound(PayloadModel payload)
    {
        if (string.IsNullOrEmpty(payload.Hash) || ValidatorRosterResolution.DecodePayloadData(payload.Data) is not { } bytes)
            return false;

        try
        {
            var element = JsonSerializer.Deserialize<JsonElement>(bytes);
            var hash = Convert.ToHexString(SHA256.HashData(
                Encoding.UTF8.GetBytes(JsonSerializer.Serialize(element, PayloadHashOptions))));
            return string.Equals(hash, payload.Hash, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// The proposer signature, verified by <see cref="ConsensusSignatureVerifier"/> (the Validator's rule) against
    /// the roster as of docket N−1. Null when it verifies; the reason otherwise.
    /// </summary>
    private async Task<string?> VerifyProposerAsync(
        string registerId,
        CachedDocket docket,
        LedgerSignature signature,
        IReadOnlyList<TransactionModel> bound,
        IRegisterServiceClient registerClient,
        CancellationToken ct)
    {
        if (!GovernanceKeyMatcher.TryDecode(signature.PublicKey, out var publicKey)
            || !GovernanceKeyMatcher.TryDecode(signature.Signature, out var signatureBytes))
        {
            return "Proposer signature verification failed: the key or signature is not decodable";
        }

        IReadOnlyList<ValidatorRosterEntry>? roster;
        if (docket.Version == 0)
        {
            // The Validator's genesis rule (DocketSigningRoster), over this docket's BOUND content.
            roster = ValidatorRosterResolution.GenesisValidators(PayloadJson(bound));
        }
        else
        {
            var asOf = await RosterAsOfAsync(registerId, docket.Version - 1, registerClient, ct);
            if (asOf.Error is not null)
                return $"Proposer signature verification failed: {asOf.Error}";
            roster = asOf.Roster?.Validators?.Validators;
        }

        var result = await _signatureVerifier.VerifyAsync(
            signature.Algorithm, publicKey, signatureBytes,
            ConsensusSignatureVerifier.DocketDigest(docket.DocketHash), roster, ct);

        return result.IsValid ? null : $"Proposer signature verification failed ({result.Verdict}): {result.Reason}";
    }

    private static IEnumerable<string> PayloadJson(IEnumerable<TransactionModel> transactions) =>
        transactions
            .Select(t => ValidatorRosterResolution.DecodePayloadData(t.Payloads is { Length: > 0 } p ? p[0].Data : null))
            .Where(b => b is not null)
            .Select(b => Encoding.UTF8.GetString(b!));

    /// <summary>The roster in force after docket <c>AsOf</c> (null when no roster-bearing transaction exists yet).</summary>
    private sealed record RosterState(long AsOf, RegisterControlRecord? Roster);

    /// <summary>A resolution: the roster state, or why it could not be read (a refusal — retried next pass).</summary>
    private sealed record RosterResolution(RegisterControlRecord? Roster, string? Error);

    private readonly ConcurrentDictionary<string, RosterState> _rosterStates = new();

    /// <summary>
    /// The roster in force after docket <paramref name="asOfDocket"/>, by the Validator's rule
    /// (<see cref="ValidatorRosterResolution.LatestRoster"/>: the last populated roster in ledger order), read from
    /// the CONTENT of the dockets the local Register holds — not from its type-filtered governance history, whose
    /// filter is the unsigned type label (review F2) and whose client returns an empty page on error (F3).
    /// </summary>
    /// <remarks>
    /// <para>
    /// The state advances only on success: after a docket is written from its bound transactions
    /// (<see cref="AdvanceRosterState"/>), or here by reading the dockets after the last resolved height. A read that
    /// fails (the client returns null for an error and a 404 alike, and a docket below the chain head must exist)
    /// refuses and changes nothing, so no fallback is ever memoised (F3). No history page cap applies (F6).
    /// </para>
    /// <para>
    /// A docket carrying more than one roster-bearing transaction is refused: the Validator orders such ties by its
    /// store's order, which this node cannot reproduce.
    /// </para>
    /// </remarks>
    private async Task<RosterResolution> RosterAsOfAsync(
        string registerId, long asOfDocket, IRegisterServiceClient registerClient, CancellationToken ct)
    {
        var known = _rosterStates.TryGetValue(registerId, out var state) && state.AsOf <= asOfDocket ? state : null;
        if (known is not null && known.AsOf == asOfDocket)
            return new RosterResolution(known.Roster, null);

        // Newest docket first, down to the last resolved height (or genesis): the first roster found is the latest.
        var stopBelow = known?.AsOf ?? -1;
        RegisterControlRecord? found = null;
        for (var n = asOfDocket; n > stopBelow && found is null; n--)
        {
            var docket = await registerClient.ReadDocketAsync(registerId, n, ct);
            if (docket is null)
                return new RosterResolution(null, $"docket {n} could not be read from the local Register");

            var transactions = new List<TransactionModel>(docket.Transactions.Count);
            foreach (var stub in docket.Transactions)
            {
                var tx = await registerClient.GetTransactionAsync(registerId, stub.TxId, ct);
                if (tx is null)
                    return new RosterResolution(null, $"transaction {stub.TxId} of docket {n} could not be read");
                transactions.Add(tx);
            }

            if (transactions.Count(t => ValidatorRosterResolution.TryReadRoster(t) is not null) > 1)
                return new RosterResolution(null, $"docket {n} carries more than one roster; their order is ambiguous");

            found = ValidatorRosterResolution.LatestRoster(transactions)?.Roster;
        }

        var roster = found ?? known?.Roster;
        // Monotonic: the state only ever moves forward. Resolving an OLDER height (a re-offered old docket) answers
        // for that height without touching the state.
        _rosterStates.AddOrUpdate(registerId,
            new RosterState(asOfDocket, roster),
            (_, current) => current.AsOf < asOfDocket ? new RosterState(asOfDocket, roster) : current);
        return new RosterResolution(roster, null);
    }

    /// <summary>
    /// After docket <paramref name="docketNumber"/> is written from <paramref name="bound"/>, the roster state moves
    /// to it — only from the state for the docket before (never backwards, never from a refusal).
    /// </summary>
    private void AdvanceRosterState(string registerId, long docketNumber, IReadOnlyList<TransactionModel> bound)
    {
        var latest = ValidatorRosterResolution.LatestRoster(bound)?.Roster;
        if (docketNumber == 0)
        {
            _rosterStates[registerId] = new RosterState(0, latest);
            return;
        }

        if (_rosterStates.TryGetValue(registerId, out var state) && state.AsOf == docketNumber - 1)
            _rosterStates[registerId] = new RosterState(docketNumber, latest ?? state.Roster);
    }

    private static DocketModel BuildDocketModel(
        string registerId, CachedDocket docket, DocketHeaderFields header, List<TransactionModel> transactions) => new()
    {
        DocketId = header.DocketId ?? docket.DocketHash,
        RegisterId = registerId,
        DocketNumber = docket.Version,
        PreviousHash = docket.PreviousHash,
        DocketHash = docket.DocketHash,
        CreatedAt = header.CreatedAt,
        Transactions = transactions,
        ProposerValidatorId = header.ProposerValidatorId,
        MerkleRoot = header.MerkleRoot,
        ProposerSignature = header.ProposerSignature,
        // SEC-016 PR 10d: the Register verifies a replicated docket's signer identity as history and records the
        // verdict; it never refuses one — which is why this service must.
        ReplicatedFromPeer = true
    };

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
