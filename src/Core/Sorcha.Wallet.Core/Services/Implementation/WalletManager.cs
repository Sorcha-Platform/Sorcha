// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.Enums;
using WalletEntity = Sorcha.Wallet.Core.Domain.Entities.Wallet;
using Sorcha.Wallet.Core.Domain.Events;
using Sorcha.Wallet.Core.Domain.ValueObjects;
using Sorcha.Wallet.Core.Encryption.Configuration;
using Sorcha.Wallet.Core.Encryption.Interfaces;
using Sorcha.Wallet.Core.Events.Interfaces;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Contracts.Constants;

namespace Sorcha.Wallet.Core.Services.Implementation;

/// <summary>
/// Main wallet service implementation that orchestrates all wallet operations.
/// </summary>
public class WalletManager : IWalletService
{
    private readonly IKeyManagementService _keyManagement;
    private readonly ITransactionService _transactionService;
    private readonly IDelegationService _delegationService;
    private readonly IWalletRepository _repository;
    private readonly IEventPublisher _eventPublisher;
    private readonly IRecoveryKeyService _recoveryKeyService;
    private readonly ISigningProvider? _signingProvider;
    private readonly WalletKeyManagementOptions _keyManagementOptions;
    private readonly IPurposeKeyCustodian _purposeKeys;
    private readonly IEnvelopeKeyCustodian _envelopeKeys;
    private readonly Sorcha.Cryptography.Core.PqcEncapsulationProvider _kem = new();
    private readonly ILogger<WalletManager> _logger;

    /// <summary>
    /// Initializes a new instance of the <see cref="WalletManager"/> class.
    /// The main orchestrator for all wallet operations including creation, recovery, address generation,
    /// transaction signing, and access control. Coordinates between key management, transaction services,
    /// delegation, and event publishing.
    /// </summary>
    /// <param name="keyManagement">Service for cryptographic key operations and HD wallet management.</param>
    /// <param name="transactionService">Service for transaction signing and verification.</param>
    /// <param name="delegationService">Service for access control and permission management.</param>
    /// <param name="repository">Repository for wallet data persistence.</param>
    /// <param name="eventPublisher">Publisher for wallet domain events (audit and notification).</param>
    /// <param name="logger">Logger for wallet operations and error tracking.</param>
    /// <param name="recoveryKeyService">Service for recovery key management.</param>
    /// <param name="signingProvider">Optional KMS signing provider for KMS-resident wallets.</param>
    /// <param name="keyManagementOptions">Optional key management options including signing policy.</param>
    /// <param name="purposeKeyCustodian">
    /// Derives purpose keys while the phrase is in hand and serves them from storage (SEC-016 D5 = A).
    /// When null, a custodian over <paramref name="repository"/> with the ledger plan (slots 100-103)
    /// is used; the Wallet Service registers one with its wider plan.
    /// </param>
    /// <param name="envelopeKeyCustodian">
    /// Derives the slot-110 envelope-encryption key while the phrase is in hand and serves it from
    /// storage (SEC-016 design §3.1). When null, one over <paramref name="repository"/> is used.
    /// </param>
    public WalletManager(
        IKeyManagementService keyManagement,
        ITransactionService transactionService,
        IDelegationService delegationService,
        IWalletRepository repository,
        IEventPublisher eventPublisher,
        ILogger<WalletManager> logger,
        IRecoveryKeyService recoveryKeyService,
        ISigningProvider? signingProvider = null,
        IOptions<WalletKeyManagementOptions>? keyManagementOptions = null,
        IPurposeKeyCustodian? purposeKeyCustodian = null,
        IEnvelopeKeyCustodian? envelopeKeyCustodian = null)
    {
        _keyManagement = keyManagement ?? throw new ArgumentNullException(nameof(keyManagement));
        _transactionService = transactionService ?? throw new ArgumentNullException(nameof(transactionService));
        _delegationService = delegationService ?? throw new ArgumentNullException(nameof(delegationService));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _eventPublisher = eventPublisher ?? throw new ArgumentNullException(nameof(eventPublisher));
        _recoveryKeyService = recoveryKeyService ?? throw new ArgumentNullException(nameof(recoveryKeyService));
        _signingProvider = signingProvider;
        _keyManagementOptions = keyManagementOptions?.Value ?? new WalletKeyManagementOptions();
        _purposeKeys = purposeKeyCustodian ?? new PurposeKeyCustodian(_keyManagement, _repository);
        _envelopeKeys = envelopeKeyCustodian
            ?? new EnvelopeKeyCustodian(_keyManagement, _repository);
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc/>
    public async Task<(WalletEntity Wallet, Mnemonic Mnemonic)> CreateWalletAsync(
        string name,
        string algorithm,
        string owner,
        string tenant,
        int wordCount = 24,
        string? passphrase = null,
        SigningMode? signingModeOverride = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(algorithm))
            throw new ArgumentException("Algorithm cannot be empty", nameof(algorithm));
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner cannot be empty", nameof(owner));
        if (string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Tenant cannot be empty", nameof(tenant));

        // Compute derivation path first so path-based signing mode resolution works
        var derivationPath = DerivationPath.CreateBip44(0, 0, 0, 0).Path;

        // Resolve signing mode: API override → path match → policy default
        var signingMode = ResolveSigningMode(signingModeOverride, derivationPath);

        // Validate KmsResident requirements
        if (signingMode == SigningMode.KmsResident)
        {
            if (!algorithm.Equals("NISTP256", StringComparison.OrdinalIgnoreCase) &&
                !algorithm.Equals("P-256", StringComparison.OrdinalIgnoreCase) &&
                !algorithm.Equals("P256", StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException(
                    $"KMS-resident signing requires NIST P-256 algorithm, but '{algorithm}' was requested.");
            }

            if (_signingProvider is null)
            {
                throw new InvalidOperationException(
                    "KMS-resident signing mode is configured but no ISigningProvider is registered. " +
                    "Register an Azure Key Vault or compatible KMS provider.");
            }
        }

        try
        {
            _logger.LogInformation(
                "Creating wallet for owner {Owner} using {Algorithm} (SigningMode={SigningMode})",
                owner, algorithm, signingMode);

            if (signingMode == SigningMode.KmsResident)
            {
                return await CreateKmsResidentWalletAsync(
                    name, algorithm, owner, tenant, cancellationToken);
            }

            return await CreateLocalWalletAsync(
                name, algorithm, owner, tenant, wordCount, passphrase, cancellationToken);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to create wallet for owner {Owner}", owner);
            throw;
        }
    }

    /// <summary>
    /// Resolves the effective signing mode using a priority chain:
    /// 1. API caller override (if <see cref="WalletKeyManagementOptions.AllowSigningModeOverride"/> is true)
    /// 2. Policy default (<see cref="WalletKeyManagementOptions.DefaultSigningMode"/>)
    /// </summary>
    /// <param name="apiOverride">Optional signing mode requested by the API caller.</param>
    /// <param name="derivationPath">Optional derivation path to match against KmsResidentPaths.</param>
    /// <returns>The resolved <see cref="SigningMode"/>.</returns>
    internal SigningMode ResolveSigningMode(SigningMode? apiOverride, string? derivationPath = null)
    {
        // 1. API override (highest priority)
        if (apiOverride.HasValue && _keyManagementOptions.AllowSigningModeOverride)
        {
            _logger.LogDebug("Signing mode resolved from API override: {Mode}", apiOverride.Value);
            return apiOverride.Value;
        }

        // 2. Derivation path match against KmsResidentPaths
        if (!string.IsNullOrWhiteSpace(derivationPath) && _keyManagementOptions.KmsResidentPaths.Count > 0)
        {
            foreach (var kmsPath in _keyManagementOptions.KmsResidentPaths)
            {
                if (derivationPath.Equals(kmsPath, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.LogDebug(
                        "Signing mode resolved from KmsResidentPaths match ({Path}): KmsResident",
                        derivationPath);
                    return SigningMode.KmsResident;
                }
            }
        }

        // 3. Policy default
        var defaultMode = _keyManagementOptions.DefaultSigningMode;
        _logger.LogDebug("Signing mode resolved from policy default: {Mode}", defaultMode);
        return defaultMode;
    }

    /// <summary>
    /// Creates a wallet with local key storage (existing flow).
    /// </summary>
    private async Task<(WalletEntity Wallet, Mnemonic Mnemonic)> CreateLocalWalletAsync(
        string name, string algorithm, string owner, string tenant,
        int wordCount, string? passphrase, CancellationToken cancellationToken)
    {
        // Generate mnemonic
        var mnemonic = Mnemonic.Generate(wordCount);

        // Derive master key from mnemonic
        var masterKey = await _keyManagement.DeriveMasterKeyAsync(mnemonic, passphrase);

        // Derive first key at BIP44 path m/44'/0'/0'/0/0
        var path = DerivationPath.CreateBip44(0, 0, 0, 0);
        var (privateKey, publicKey) = await _keyManagement.DeriveKeyAtPathAsync(
            masterKey, path, algorithm);

        // Generate wallet address
        var address = await _keyManagement.GenerateAddressAsync(publicKey, algorithm);

        // Encrypt private key
        var (encryptedKey, keyId) = await _keyManagement.EncryptPrivateKeyAsync(
            privateKey, string.Empty);

        // SEC-016 D5 = A: derive every purpose key now, while the phrase is in hand. The service keeps
        // no seed, so this is the only moment they can be derived. Saved in the same write as the wallet.
        var derivedKeys = await _purposeKeys.DeriveAsync(
            address, algorithm, mnemonic, passphrase, keyId, cancellationToken);

        // SEC-016 design 3.1: the envelope-encryption key (slot 110) too, and its binding statement,
        // signed now because the primary private key is in hand. Then the primary key is zeroed.
        WalletEncryptionKey? envelopeKey;
        try
        {
            envelopeKey = await _envelopeKeys.DeriveAsync(
                address, algorithm, privateKey, mnemonic, passphrase, keyId, keyVersion: 1, cancellationToken);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
        }

        // Create wallet entity
        var wallet = new WalletEntity
        {
            Address = address,
            PublicKey = Convert.ToBase64String(publicKey),
            EncryptedPrivateKey = encryptedKey,
            EncryptionKeyId = keyId,
            Algorithm = algorithm,
            Owner = owner,
            Tenant = tenant,
            Name = name,
            SigningMode = SigningMode.Local,
            Status = WalletStatus.Active,
            CreatedAt = DateTime.UtcNow,
            LastAccessedAt = DateTime.UtcNow,
            Metadata = new Dictionary<string, string>
            {
                ["WordCount"] = mnemonic.WordCount.ToString(),
                ["DerivationPath"] = path.Path
            },
            DerivedKeys = derivedKeys.ToList(),
            EncryptionKeys = envelopeKey is null ? new List<WalletEncryptionKey>() : [envelopeKey]
        };

        // Generate recovery key and encrypt master key (Feature 060)
        {
            try
            {
                var recoveryKey = await _recoveryKeyService.GenerateRecoveryKeyAsync(cancellationToken);
                wallet.EncryptedMasterKeyBlob = await _recoveryKeyService.EncryptMasterKeyAsync(
                    masterKey, recoveryKey, cancellationToken);
                wallet.RecoveryEnabled = true;

                _logger.LogDebug("Recovery key generated for wallet {Address}", address);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex,
                    "Failed to generate recovery key for wallet {Address} ��� wallet created without recovery",
                    address);
            }
        }

        // Save to repository
        await _repository.AddAsync(wallet, cancellationToken);

        // Publish event
        await _eventPublisher.PublishAsync(new WalletCreatedEvent
        {
            WalletAddress = wallet.Address,
            OccurredAt = wallet.CreatedAt,
            Owner = wallet.Owner,
            Tenant = wallet.Tenant,
            Algorithm = wallet.Algorithm,
            Name = wallet.Name
        }, cancellationToken);

        _logger.LogInformation("Created Local wallet {Address} for owner {Owner}", wallet.Address, owner);
        return (wallet, mnemonic);
    }

    /// <summary>
    /// Creates a wallet with KMS-resident signing keys. Private key never leaves the KMS.
    /// </summary>
    private async Task<(WalletEntity Wallet, Mnemonic Mnemonic)> CreateKmsResidentWalletAsync(
        string name, string algorithm, string owner, string tenant,
        CancellationToken cancellationToken)
    {
        // Create signing key in KMS
        var kmsKeyId = $"wallet-{Guid.NewGuid():N}";
        var kmsKeyInfo = await _keyManagement.CreateKmsSigningKeyAsync(
            kmsKeyId, algorithm, cancellationToken);

        // Generate address from the KMS public key
        var address = await _keyManagement.GenerateAddressAsync(kmsKeyInfo.PublicKey, algorithm);

        // Generate a dummy mnemonic for API compatibility (not used for signing)
        var mnemonic = Mnemonic.Generate(12);

        // Create wallet entity — no encrypted private key for KMS-resident wallets
        var wallet = new WalletEntity
        {
            Address = address,
            PublicKey = Convert.ToBase64String(kmsKeyInfo.PublicKey),
            EncryptedPrivateKey = string.Empty, // No local private key
            EncryptionKeyId = string.Empty, // No local encryption key
            Algorithm = algorithm,
            Owner = owner,
            Tenant = tenant,
            Name = name,
            SigningMode = SigningMode.KmsResident,
            KmsKeyId = kmsKeyInfo.KeyId,
            Status = WalletStatus.Active,
            CreatedAt = DateTime.UtcNow,
            LastAccessedAt = DateTime.UtcNow,
            Metadata = new Dictionary<string, string>
            {
                ["SigningMode"] = "KmsResident",
                ["KmsKeyId"] = kmsKeyInfo.KeyId
            }
        };

        // Save to repository
        await _repository.AddAsync(wallet, cancellationToken);

        // Publish event
        await _eventPublisher.PublishAsync(new WalletCreatedEvent
        {
            WalletAddress = wallet.Address,
            OccurredAt = wallet.CreatedAt,
            Owner = wallet.Owner,
            Tenant = wallet.Tenant,
            Algorithm = wallet.Algorithm,
            Name = wallet.Name
        }, cancellationToken);

        _logger.LogInformation(
            "Created KMS-resident wallet {Address} for owner {Owner} (KmsKeyId={KmsKeyId})",
            wallet.Address, owner, kmsKeyInfo.KeyId);

        return (wallet, mnemonic);
    }

    /// <inheritdoc/>
    public async Task<WalletEntity> RecoverWalletAsync(
        Mnemonic mnemonic,
        string name,
        string algorithm,
        string owner,
        string tenant,
        string? passphrase = null,
        CancellationToken cancellationToken = default)
    {
        if (mnemonic == null)
            throw new ArgumentNullException(nameof(mnemonic));
        if (string.IsNullOrWhiteSpace(algorithm))
            throw new ArgumentException("Algorithm cannot be empty", nameof(algorithm));
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner cannot be empty", nameof(owner));
        if (string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Tenant cannot be empty", nameof(tenant));

        try
        {
            _logger.LogInformation("Recovering wallet for owner {Owner} using {Algorithm}", owner, algorithm);

            // Derive master key
            var masterKey = await _keyManagement.DeriveMasterKeyAsync(mnemonic, passphrase);

            // Derive first address to use as primary wallet address
            var primaryPath = DerivationPath.CreateBip44(0, 0, 0, 0);
            var (primaryPrivateKey, primaryPublicKey) = await _keyManagement.DeriveKeyAtPathAsync(
                masterKey, primaryPath, algorithm);

            var address = await _keyManagement.GenerateAddressAsync(primaryPublicKey, algorithm);
            try
            {

                // Check if wallet already exists
                var existing = await _repository.GetByAddressAsync(address, false, false, false, cancellationToken);
                if (existing != null && existing.Status != WalletStatus.Deleted)
                {
                    throw new InvalidOperationException($"Wallet {address} already exists and is not deleted");
                }

                // If wallet was soft-deleted, reactivate it instead of creating a new one
                if (existing != null && existing.Status == WalletStatus.Deleted)
                {
                    // The phrase is in hand: store any purpose key this wallet does not hold yet (one added
                    // to the plan after it was created). A key it already holds is left untouched. Done
                    // BEFORE reactivating: if it failed afterwards, recover would refuse the now-active
                    // address and the missing keys could never be added.
                    await AddMissingPurposeKeysAsync(existing, mnemonic, passphrase, cancellationToken);
                    await AddMissingEnvelopeKeyAsync(existing, primaryPrivateKey, mnemonic, passphrase, cancellationToken);

                    existing.Status = WalletStatus.Active;
                    existing.Name = name;
                    existing.UpdatedAt = DateTime.UtcNow;
                    existing.LastAccessedAt = DateTime.UtcNow;
                    existing.DeletedAt = null;
                    existing.Metadata["Recovered"] = "true";
                    existing.Metadata["RecoveredAt"] = DateTime.UtcNow.ToString("O");

                    await _repository.UpdateAsync(existing, cancellationToken);

                    // Publish reactivation event
                    await _eventPublisher.PublishAsync(new WalletRecoveredEvent
                    {
                        WalletAddress = existing.Address,
                        OccurredAt = DateTime.UtcNow,
                        Owner = existing.Owner,
                        Tenant = existing.Tenant,
                        Algorithm = existing.Algorithm
                    }, cancellationToken);

                    _logger.LogInformation("Reactivated soft-deleted wallet {Address} for owner {Owner}",
                        existing.Address, owner);
                    return existing;
                }

                var wallet = await PersistMnemonicWalletAsync(
                    address, primaryPrivateKey, primaryPublicKey, mnemonic, passphrase,
                    algorithm, owner, tenant, name,
                    new Dictionary<string, string>
                    {
                        ["WordCount"] = mnemonic.WordCount.ToString(),
                        ["Recovered"] = "true"
                    },
                    cancellationToken);

                // Publish event
                await _eventPublisher.PublishAsync(new WalletRecoveredEvent
                {
                    WalletAddress = wallet.Address,
                    OccurredAt = wallet.CreatedAt,
                    Owner = wallet.Owner,
                    Tenant = wallet.Tenant,
                    Algorithm = wallet.Algorithm
                }, cancellationToken);

                _logger.LogInformation("Recovered wallet {Address} for owner {Owner}", wallet.Address, owner);
                return wallet;
            }
            finally
            {
                // SEC-016 PR 8 review (D): the primary private key is zeroed on every path.
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(primaryPrivateKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to recover wallet for owner {Owner}", owner);
            throw;
        }
    }

    /// <summary>Metadata key on a hybrid wallet's CLASSICAL half naming its PQC half (#1756).</summary>
    public const string HybridPqcAddressKey = "HybridPqcAddress";

    /// <summary>Metadata key on a hybrid wallet's PQC half naming its classical half (#1756).</summary>
    public const string HybridClassicalAddressKey = "HybridClassicalAddress";

    /// <summary>
    /// The PQC algorithms a hybrid wallet may pair with its classical key: signature algorithms
    /// only. ML-KEM is an encapsulation algorithm — a companion that cannot sign would make every
    /// hybrid signature fail.
    /// </summary>
    public static bool IsHybridCompanionAlgorithm(string? algorithm) =>
        Sorcha.Cryptography.Utilities.AlgorithmMapper.TryParseAlgorithm(algorithm, out var network)
        && network is Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65
            or Sorcha.Cryptography.Enums.WalletNetworks.SLH_DSA_128s
            or Sorcha.Cryptography.Enums.WalletNetworks.SLH_DSA_192s;

    /// <summary>
    /// Creates the post-quantum half of a hybrid wallet from the SAME recovery phrase as its
    /// classical half, persists it, and links the two (#1756).
    /// </summary>
    /// <remarks>
    /// Hybrid creation used to generate a random PQC key, return its address, and discard the
    /// private key — so the PQC half was backed by nothing, could never sign, and was not in the
    /// phrase. Since #1689 every PQC algorithm derives deterministically, so the companion is
    /// derived from the phrase (its per-algorithm HKDF domain separation keeps it distinct from the
    /// classical key at the same path) and is recoverable exactly like any other wallet: recover
    /// the phrase with the PQC algorithm. The two-way link is what the hybrid sign path checks, so
    /// a caller can only ever pair a wallet with ITS OWN companion.
    /// </remarks>
    public async Task<WalletEntity> CreateHybridCompanionAsync(
        WalletEntity classical,
        Mnemonic mnemonic,
        string pqcAlgorithm,
        string? passphrase = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(classical);
        ArgumentNullException.ThrowIfNull(mnemonic);
        if (!IsHybridCompanionAlgorithm(pqcAlgorithm))
        {
            throw new ArgumentException(
                $"'{pqcAlgorithm}' cannot be a hybrid wallet's PQC half; use ML-DSA-65, SLH-DSA-128s or SLH-DSA-192s.",
                nameof(pqcAlgorithm));
        }

        var masterKey = await _keyManagement.DeriveMasterKeyAsync(mnemonic, passphrase);
        var (privateKey, publicKey) = await _keyManagement.DeriveKeyAtPathAsync(
            masterKey, DerivationPath.CreateBip44(0, 0, 0, 0), pqcAlgorithm);
        var address = await _keyManagement.GenerateAddressAsync(publicKey, pqcAlgorithm);

        WalletEntity companion;
        try
        {
            companion = await PersistMnemonicWalletAsync(
                address, privateKey, publicKey, mnemonic, passphrase,
                pqcAlgorithm, classical.Owner, classical.Tenant, $"{classical.Name} (PQC)",
                new Dictionary<string, string>
                {
                    ["WordCount"] = mnemonic.WordCount.ToString(),
                    [HybridClassicalAddressKey] = classical.Address
                },
                cancellationToken);
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
        }

        classical.Metadata[HybridPqcAddressKey] = companion.Address;
        classical.UpdatedAt = DateTime.UtcNow;
        await _repository.UpdateAsync(classical, cancellationToken);

        _logger.LogInformation("Created hybrid PQC companion {PqcAddress} ({Algorithm}) for wallet {Address}",
            companion.Address, pqcAlgorithm, classical.Address);
        return companion;
    }

    /// <summary>
    /// Encrypts a mnemonic-derived primary key, derives and encrypts its purpose keys, and persists the
    /// wallet. The one place a restored or companion wallet entity is assembled, shared by recovery and
    /// hybrid companions. No seed is stored.
    /// </summary>
    private async Task<WalletEntity> PersistMnemonicWalletAsync(
        string address,
        byte[] primaryPrivateKey,
        byte[] primaryPublicKey,
        Mnemonic mnemonic,
        string? passphrase,
        string algorithm,
        string owner,
        string tenant,
        string name,
        Dictionary<string, string> metadata,
        CancellationToken cancellationToken)
    {
        // The primary private key is consumed here and zeroed when this method returns, on every path.
        try
        {
            // Encrypt private key
            var (encryptedKey, keyId) = await _keyManagement.EncryptPrivateKeyAsync(
                primaryPrivateKey, string.Empty);

            // SEC-016 D5 = A: derive and store the purpose keys from the BIP39 seed now, exactly as
            // creation does, so the original and the restored wallet hold the same keys (F3). The seed
            // itself is NOT stored: until this change it was written to EncryptedMasterKeyBlob (#471),
            // which was mnemonic-equivalent custody, and only restored wallets carried it.
            var derivedKeys = await _purposeKeys.DeriveAsync(
                address, algorithm, mnemonic, passphrase, keyId, cancellationToken);

            // SEC-016 design 3.1: the slot-110 envelope-encryption key and its binding, as creation does.
            // A hybrid companion derives the same KEM key as its classical half (same phrase, same path,
            // same HKDF info); each half carries its own binding, to its own address.
            var envelopeKey = await _envelopeKeys.DeriveAsync(
                address, algorithm, primaryPrivateKey, mnemonic, passphrase, keyId, keyVersion: 1, cancellationToken);

            var wallet = new WalletEntity
            {
                Address = address,
                PublicKey = Convert.ToBase64String(primaryPublicKey),
                EncryptedPrivateKey = encryptedKey,
                EncryptionKeyId = keyId,
                DerivedKeys = derivedKeys.ToList(),
                EncryptionKeys = envelopeKey is null ? new List<WalletEncryptionKey>() : [envelopeKey],
                Algorithm = algorithm,
                Owner = owner,
                Tenant = tenant,
                Name = name,
                Status = WalletStatus.Active,
                CreatedAt = DateTime.UtcNow,
                LastAccessedAt = DateTime.UtcNow,
                Metadata = metadata
            };

            await _repository.AddAsync(wallet, cancellationToken);
            return wallet;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(primaryPrivateKey);
        }
    }

    /// <summary>
    /// Stores the purpose keys in the plan that <paramref name="wallet"/> does not hold yet. Used when
    /// a phrase is re-entered for a wallet that already exists, the only way to give an existing
    /// wallet a context added after it was created.
    /// </summary>
    private async Task AddMissingPurposeKeysAsync(
        WalletEntity wallet, Mnemonic mnemonic, string? passphrase, CancellationToken cancellationToken)
    {
        var held = (await _repository.GetDerivedKeysAsync(wallet.Address, cancellationToken))
            .Select(k => k.DerivationContext)
            .ToHashSet(StringComparer.Ordinal);

        var derived = await _purposeKeys.DeriveAsync(
            wallet.Address, wallet.Algorithm, mnemonic, passphrase, wallet.EncryptionKeyId, cancellationToken);
        var missing = derived.Where(k => !held.Contains(k.DerivationContext)).ToList();

        if (missing.Count > 0)
        {
            await _repository.AddDerivedKeysAsync(missing, cancellationToken);
            _logger.LogInformation("Stored {Count} missing purpose keys for wallet {Address}",
                missing.Count, wallet.Address);
        }
    }

    /// <summary>
    /// Stores the version-1 envelope-encryption key for an existing wallet that has none (one created
    /// before SEC-016 PR 8), now that the phrase is in hand. A wallet that already holds keys is left
    /// untouched.
    /// </summary>
    private async Task AddMissingEnvelopeKeyAsync(
        WalletEntity wallet, byte[] primaryPrivateKey, Mnemonic mnemonic, string? passphrase,
        CancellationToken cancellationToken)
    {
        if ((await _repository.GetEncryptionKeysAsync(wallet.Address, cancellationToken)).Count > 0)
            return;

        var key = await _envelopeKeys.DeriveAsync(
            wallet.Address, wallet.Algorithm, primaryPrivateKey, mnemonic, passphrase,
            wallet.EncryptionKeyId, keyVersion: 1, cancellationToken);
        if (key is not null)
        {
            await _repository.AddEncryptionKeyAsync(key, cancellationToken);
            _logger.LogInformation("Stored the missing envelope-encryption key for wallet {Address}", wallet.Address);
        }
    }

    /// <inheritdoc/>
    public async Task<WalletEntity?> GetWalletAsync(
        string address,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Address cannot be empty", nameof(address));

        try
        {
            // Include addresses by default for address management features
            var wallet = await _repository.GetByAddressAsync(address, includeAddresses: true, false, false, cancellationToken);

            if (wallet != null)
            {
                // Update last accessed time
                wallet.LastAccessedAt = DateTime.UtcNow;
                await _repository.UpdateAsync(wallet, cancellationToken);
            }

            return wallet;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get wallet {Address}", address);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<IEnumerable<WalletEntity>> GetWalletsByOwnerAsync(
        string owner,
        string tenant,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(owner))
            throw new ArgumentException("Owner cannot be empty", nameof(owner));
        if (string.IsNullOrWhiteSpace(tenant))
            throw new ArgumentException("Tenant cannot be empty", nameof(tenant));

        try
        {
            var wallets = await _repository.GetByOwnerAsync(owner, tenant, cancellationToken);
            return wallets;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to get wallets for owner {Owner}", owner);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<WalletEntity> UpdateWalletAsync(
        string address,
        string? name = null,
        string? description = null,
        Dictionary<string, string>? tags = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Address cannot be empty", nameof(address));

        try
        {
            var wallet = await _repository.GetByAddressAsync(address, false, false, false, cancellationToken);
            if (wallet == null)
            {
                throw new InvalidOperationException($"Wallet {address} not found");
            }

            // Update fields
            if (name != null)
                wallet.Name = name;

            if (description != null)
                wallet.Description = description;

            if (tags != null)
            {
                foreach (var tag in tags)
                {
                    wallet.Metadata[tag.Key] = tag.Value;
                }
            }

            wallet.LastAccessedAt = DateTime.UtcNow;
            await _repository.UpdateAsync(wallet, cancellationToken);

            _logger.LogDebug("Updated wallet {Address}", wallet.Address);
            return wallet;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to update wallet {Address}", address);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task DeleteWalletAsync(
        string address,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(address))
            throw new ArgumentException("Address cannot be empty", nameof(address));

        try
        {
            var wallet = await _repository.GetByAddressAsync(address, false, false, false, cancellationToken);
            if (wallet == null)
            {
                throw new InvalidOperationException($"Wallet {address} not found");
            }

            // Soft delete by changing status
            var previousStatus = wallet.Status;
            wallet.Status = WalletStatus.Deleted;
            wallet.UpdatedAt = DateTime.UtcNow;
            wallet.LastAccessedAt = DateTime.UtcNow;
            await _repository.UpdateAsync(wallet, cancellationToken);

            await _eventPublisher.PublishAsync(new WalletStatusChangedEvent
            {
                WalletAddress = wallet.Address,
                OldStatus = previousStatus,
                NewStatus = WalletStatus.Deleted
            }, cancellationToken);

            _logger.LogInformation("Deleted wallet {Address}", address);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to delete wallet {Address}", address);
            throw;
        }
    }

    /// <inheritdoc/>
    [Obsolete("Use RegisterDerivedAddressAsync for client-side derivation instead", true)]
    public Task<WalletAddress> GenerateAddressAsync(
        string walletAddress,
        int index,
        bool isChange = false,
        string? label = null,
        CancellationToken cancellationToken = default)
    {
        throw new NotSupportedException(
            "Server-side address generation is not supported. Use RegisterDerivedAddressAsync instead.");
    }

    /// <summary>
    /// Registers a client-derived HD wallet address.
    /// The client derives the address locally and provides the public key and derivation path.
    /// This maintains security by never storing the mnemonic on the server.
    /// </summary>
    /// <param name="walletAddress">Parent wallet address</param>
    /// <param name="derivedPublicKey">Public key derived by client (base64 encoded)</param>
    /// <param name="derivedAddress">The derived wallet address</param>
    /// <param name="derivationPath">BIP44 derivation path (e.g., m/44'/0'/0'/0/1)</param>
    /// <param name="label">Optional label for the address</param>
    /// <param name="notes">Optional notes</param>
    /// <param name="tags">Optional tags for categorization</param>
    /// <param name="metadata">Optional metadata dictionary</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>The created WalletAddress entity</returns>
    /// <exception cref="ArgumentException">If parameters are invalid</exception>
    /// <exception cref="InvalidOperationException">If wallet not found or validation fails</exception>
    public async Task<WalletAddress> RegisterDerivedAddressAsync(
        string walletAddress,
        string derivedPublicKey,
        string derivedAddress,
        string derivationPath,
        string? label = null,
        string? notes = null,
        string? tags = null,
        Dictionary<string, string>? metadata = null,
        CancellationToken cancellationToken = default)
    {
        // Validate inputs
        if (string.IsNullOrWhiteSpace(walletAddress))
            throw new ArgumentException("Wallet address cannot be empty", nameof(walletAddress));
        if (string.IsNullOrWhiteSpace(derivedPublicKey))
            throw new ArgumentException("Derived public key cannot be empty", nameof(derivedPublicKey));
        if (string.IsNullOrWhiteSpace(derivedAddress))
            throw new ArgumentException("Derived address cannot be empty", nameof(derivedAddress));
        if (string.IsNullOrWhiteSpace(derivationPath))
            throw new ArgumentException("Derivation path cannot be empty", nameof(derivationPath));

        try
        {
            // Get parent wallet
            var wallet = await _repository.GetByAddressAsync(walletAddress, includeAddresses: true, false, false, cancellationToken);
            if (wallet == null)
            {
                throw new InvalidOperationException($"Wallet {walletAddress} not found");
            }

            // Parse and validate BIP44 derivation path
            if (!DerivationPath.TryParseBip44(derivationPath, out uint coinType, out uint account, out uint change, out uint addressIndex))
            {
                throw new ArgumentException($"Invalid BIP44 derivation path: {derivationPath}", nameof(derivationPath));
            }

            // Validate change value (must be 0 or 1)
            if (change > 1)
            {
                throw new ArgumentException($"Invalid change value in path: {change}. Must be 0 (receive) or 1 (change).", nameof(derivationPath));
            }

            bool isChange = change == 1;

            // Check for duplicate address
            if (wallet.Addresses.Any(a => a.Address == derivedAddress))
            {
                throw new InvalidOperationException($"Address {derivedAddress} already exists for this wallet");
            }

            // Check for duplicate derivation path
            if (wallet.Addresses.Any(a => a.DerivationPath == derivationPath))
            {
                throw new InvalidOperationException($"Derivation path {derivationPath} already exists for this wallet");
            }

            // Gap limit check (BIP44 recommends max 20 unused addresses)
            var unusedCount = wallet.Addresses
                .Where(a => !a.IsUsed && a.Account == account && a.IsChange == isChange)
                .Count();

            if (unusedCount >= 20)
            {
                _logger.LogWarning(
                    "Wallet {WalletAddress} has {UnusedCount} unused addresses for account {Account}, change={IsChange}. " +
                    "BIP44 recommends max 20 gap. Consider marking addresses as used.",
                    walletAddress, unusedCount, account, isChange);

                throw new InvalidOperationException(
                    $"Gap limit exceeded: {unusedCount} unused addresses already exist for account {account}, change={isChange}. " +
                    "Maximum recommended gap is 20 (BIP44). Mark existing addresses as used before generating more.");
            }

            // Create new address entity
            var walletAddressEntity = new WalletAddress
            {
                Id = Guid.NewGuid(),
                ParentWalletAddress = walletAddress,
                Address = derivedAddress,
                PublicKey = derivedPublicKey,
                DerivationPath = derivationPath,
                Index = (int)addressIndex,
                Account = account,
                IsChange = isChange,
                Label = label,
                Notes = notes,
                Tags = tags,
                IsUsed = false,
                CreatedAt = DateTime.UtcNow,
                Metadata = metadata ?? new Dictionary<string, string>()
            };

            // Add to wallet's address collection
            wallet.Addresses.Add(walletAddressEntity);
            wallet.UpdatedAt = DateTime.UtcNow;

            // Save to repository
            await _repository.UpdateAsync(wallet, cancellationToken);

            _logger.LogInformation(
                "Registered derived address {DerivedAddress} for wallet {WalletAddress} at path {Path}",
                derivedAddress, walletAddress, derivationPath);

            return walletAddressEntity;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to register derived address for wallet {Address}", walletAddress);
            throw;
        }
    }

    /// <inheritdoc/>
    public async Task<(byte[] Signature, byte[] PublicKey)> SignTransactionAsync(
        string walletAddress,
        byte[] transactionData,
        string? derivationPath = null,
        bool isPreHashed = false,
        CancellationToken cancellationToken = default)
    {
        var result = await SignTransactionWithAlgorithmAsync(
            walletAddress, transactionData, derivationPath, isPreHashed, cancellationToken);
        return (result.Signature, result.PublicKey);
    }

    /// <summary>
    /// Signs transaction data and reports the algorithm that signed it (SEC-016 F4).
    /// </summary>
    /// <remarks>
    /// The primary and KMS-resident paths sign with the wallet's algorithm. A derivation path signs
    /// with the stored purpose key and ITS algorithm (SEC-016 D5 = A), which for a boundary co-key
    /// is not the wallet's. The returned name is the signing key's canonical registry name, so a
    /// caller never has to guess it.
    /// </remarks>
    /// <param name="walletAddress">Wallet address.</param>
    /// <param name="transactionData">Data to sign.</param>
    /// <param name="derivationPath">Optional derivation path (BIP44 or a <c>sorcha:*</c> context).</param>
    /// <param name="isPreHashed">Whether <paramref name="transactionData"/> is already a digest.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>The signature, verifying public key and canonical algorithm name.</returns>
    /// <exception cref="Sorcha.Cryptography.Utilities.UnknownAlgorithmException">
    /// The wallet's recorded algorithm is not in the registry.
    /// </exception>
    /// <exception cref="DerivedKeyNotFoundException">
    /// A derivation path was given and the wallet holds no stored key for it.
    /// </exception>
    public async Task<WalletSignatureResult> SignTransactionWithAlgorithmAsync(
        string walletAddress,
        byte[] transactionData,
        string? derivationPath = null,
        bool isPreHashed = false,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(walletAddress))
            throw new ArgumentException("Wallet address cannot be empty", nameof(walletAddress));
        if (transactionData == null || transactionData.Length == 0)
            throw new ArgumentException("Transaction data cannot be empty", nameof(transactionData));

        try
        {
            var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, cancellationToken);
            if (wallet == null)
            {
                throw new InvalidOperationException($"Wallet {walletAddress} not found");
            }

            // Canonical name of the wallet's algorithm, which the primary and KMS paths sign with (a
            // stored purpose key replaces it with its own below). Resolved before signing, so an
            // unrecognised recorded algorithm fails closed instead of producing an unlabelled signature.
            var algorithm = Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(wallet.Algorithm).CanonicalName;

            byte[] signature;
            byte[] publicKey;

            if (wallet.SigningMode == SigningMode.KmsResident)
            {
                // KMS-resident: sign via cloud KMS — private key never leaves the HSM
                if (string.IsNullOrWhiteSpace(wallet.KmsKeyId))
                    throw new InvalidOperationException(
                        $"Wallet {walletAddress} is KMS-resident but has no KmsKeyId.");

                // A KMS-resident wallet holds one key, its primary, and no purpose keys. Signing a
                // sorcha:docket-signing (or any purpose) request with the primary key would hand the
                // caller a valid signature from the WRONG key, silently. Refuse like a missing key.
                RefuseDerivationPathOnKmsWallet(walletAddress, derivationPath);

                _logger.LogInformation(
                    "Signing transaction for KMS-resident wallet {Address} (KmsKeyId={KmsKeyId})",
                    walletAddress, wallet.KmsKeyId);

                signature = await _keyManagement.SignWithKmsAsync(
                    wallet.KmsKeyId, transactionData, cancellationToken);
                publicKey = Convert.FromBase64String(wallet.PublicKey!);
            }
            else
            {
                byte[] signingKey;
                var signingAlgorithm = wallet.Algorithm;

                if (!string.IsNullOrWhiteSpace(derivationPath))
                {
                    // SEC-016 D5 = A: a purpose key is READ from storage, where it was put while the
                    // phrase was in hand. It is never derived from the primary key ("the leaf"): that
                    // chain fails for ML-DSA-65 / SLH-DSA-192s (F2) and gave restored wallets different
                    // keys from originals (F3). A missing key is DerivedKeyNotFoundException, naming
                    // the context, never a fallback.
                    var purposeKey = await _purposeKeys.GetAsync(wallet.Address, derivationPath, cancellationToken);
                    signingKey = purposeKey.PrivateKey;
                    publicKey = purposeKey.PublicKey;
                    signingAlgorithm = purposeKey.Algorithm;

                    _logger.LogInformation(
                        "Signing transaction for wallet {Address} with stored purpose key {Context} ({Path})",
                        walletAddress, purposeKey.DerivationContext, purposeKey.DerivationPath);
                }
                else
                {
                    // No derivation path — sign with the primary leaf private key (matches wallet.Address).
                    signingKey = await _keyManagement.DecryptPrivateKeyAsync(
                        wallet.EncryptedPrivateKey,
                        wallet.EncryptionKeyId);
                    publicKey = Convert.FromBase64String(wallet.PublicKey!);

                    _logger.LogInformation(
                        "Signing transaction for wallet {Address} with primary key",
                        walletAddress);
                }

                try
                {
                    // A stored purpose key may use a different algorithm from the wallet (a boundary
                    // co-key), so the reported name is the key's own.
                    algorithm = Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(signingAlgorithm).CanonicalName;
                    signature = await _transactionService.SignTransactionAsync(
                        transactionData, signingKey, signingAlgorithm, isPreHashed);
                }
                finally
                {
                    System.Security.Cryptography.CryptographicOperations.ZeroMemory(signingKey);
                }
            }

            // Publish event
            await _eventPublisher.PublishAsync(new TransactionSignedEvent
            {
                WalletAddress = walletAddress,
                TransactionId = Convert.ToBase64String(signature[..Math.Min(32, signature.Length)]),
                SignedBy = walletAddress
            }, cancellationToken);

            _logger.LogInformation("Signed transaction for wallet {Address} with {Algorithm}", walletAddress, algorithm);
            return new WalletSignatureResult(signature, publicKey, algorithm);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to sign transaction for wallet {Address}", walletAddress);
            throw;
        }
    }

    /// <summary>The primary key's path. A request naming it asks for the primary key, not a purpose key.</summary>
    private static readonly string PrimaryKeyPath = PurposeKeyCustodian.CanonicalPath(DerivationPath.CreateBip44(0, 0, 0, 0).Path);

    private static void RefuseDerivationPathOnKmsWallet(string walletAddress, string? derivationPath)
    {
        if (string.IsNullOrWhiteSpace(derivationPath))
            return;

        var requested = SorchaDerivationPaths.IsSystemPath(derivationPath)
            ? SorchaDerivationPaths.ResolvePath(derivationPath)
            : derivationPath;
        if (PurposeKeyCustodian.CanonicalPath(requested) != PrimaryKeyPath)
            throw new DerivedKeyNotFoundException(walletAddress, derivationPath);
    }

    /// <summary>
    /// The canonical name of the algorithm <see cref="SignTransactionWithAlgorithmAsync"/> would sign
    /// with for this wallet and derivation path, without signing or decrypting anything: the wallet's
    /// algorithm for the primary key, the stored key's for a purpose key.
    /// </summary>
    /// <exception cref="DerivedKeyNotFoundException">The wallet holds no key for the path.</exception>
    public async Task<string> ResolveSigningAlgorithmAsync(
        string walletAddress,
        string? derivationPath,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, cancellationToken)
            ?? throw new InvalidOperationException($"Wallet {walletAddress} not found");

        if (string.IsNullOrWhiteSpace(derivationPath))
            return Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(wallet.Algorithm).CanonicalName;

        if (wallet.SigningMode == SigningMode.KmsResident)
        {
            RefuseDerivationPathOnKmsWallet(walletAddress, derivationPath);
            return Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(wallet.Algorithm).CanonicalName;
        }

        var key = await _purposeKeys.GetPublicKeyAsync(walletAddress, derivationPath, cancellationToken);
        return Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(key.Algorithm).CanonicalName;
    }

    /// <summary>
    /// Decrypts a payload using the wallet's private key
    /// </summary>
    /// <param name="walletAddress">Wallet address</param>
    /// <param name="encryptedPayload">Encrypted payload bytes</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Decrypted payload</returns>
    public Task<byte[]> DecryptPayloadAsync(
        string walletAddress,
        byte[] encryptedPayload,
        CancellationToken cancellationToken = default)
        => DecryptPayloadAsync(walletAddress, encryptedPayload, wrapAlgorithm: null, keyVersion: null, cancellationToken);

    /// <summary>
    /// Decrypts a payload (typically a wrapped payload key), choosing the private key by the
    /// algorithm the wrap RECORDS (SEC-016 design §3.2, §3.3).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item>No recorded algorithm: the legacy path, the wallet's primary key with the wallet's
    ///   algorithm, exactly as before.</item>
    ///   <item>A key-encapsulation-only algorithm (<c>ML-KEM-768</c> / <c>ML_KEM_768</c>): the wallet's
    ///   envelope-encryption key at <paramref name="keyVersion"/> (default 1). A standalone ML-KEM-768
    ///   wallet, whose primary key is itself a KEM key and holds no slot-110 key, keeps using its
    ///   primary key.</item>
    ///   <item>A signing algorithm (<c>ED25519</c>, <c>NISTP256</c>, …): the wallet's primary
    ///   (signing) key, the legacy X25519 / ECIES decrypt. It must be the wallet's own algorithm.</item>
    /// </list>
    /// No case falls back to another key.
    /// </remarks>
    /// <exception cref="Sorcha.Cryptography.Utilities.UnknownAlgorithmException">The recorded algorithm is unknown.</exception>
    /// <exception cref="ArgumentException">The recorded algorithm is a signing algorithm other than the wallet's.</exception>
    /// <exception cref="EncryptionKeyNotFoundException">A KEM wrap names a key version the wallet does not hold.</exception>
    public Task<byte[]> DecryptPayloadAsync(
        string walletAddress,
        byte[] encryptedPayload,
        string? wrapAlgorithm,
        int? keyVersion,
        CancellationToken cancellationToken = default)
        => DecryptPayloadAsync(walletAddress, encryptedPayload, wrapAlgorithm, keyVersion,
            wrapVersion: null, groupId: null, recordedWalletAddress: null, cancellationToken);

    /// <summary>
    /// Decrypts a wrapped payload key, dispatching on the wrap's recorded <paramref name="wrapVersion"/>
    /// as well as its algorithm (SEC-016 design §3.3).
    /// </summary>
    /// <remarks>
    /// <list type="bullet">
    ///   <item><b>Absent (or 1):</b> a v1 wrap, as <see cref="DecryptPayloadAsync(string, byte[], string?, int?, CancellationToken)"/>
    ///   describes: a legacy classical wrap (the wallet's own key, through <c>LegacyEnvelopeDecryptor</c>)
    ///   or a pre-v2 ML-KEM wrap. <paramref name="groupId"/> is not used.</item>
    ///   <item><b>2:</b> an ML-KEM-768 wrap bound to its group and recipient
    ///   (<see cref="Sorcha.Cryptography.Core.PayloadKeyWrap"/>). The recorded algorithm must be a
    ///   key-encapsulation algorithm and <paramref name="groupId"/> is required.</item>
    ///   <item><b>Anything else</b> is refused: a reader never guesses a construction.</item>
    /// </list>
    /// </remarks>
    /// <param name="walletAddress">The wallet that opens the wrap.</param>
    /// <param name="encryptedPayload">The wrapped key.</param>
    /// <param name="wrapAlgorithm">The recorded <c>wrappedKeys[].algorithm</c>.</param>
    /// <param name="keyVersion">The recorded key version; null means 1.</param>
    /// <param name="wrapVersion">The recorded <c>wrappedKeys[].wrapVersion</c>; null means v1.</param>
    /// <param name="groupId">The recorded <c>encryptedPayloads[].groupId</c> (v2 only).</param>
    /// <param name="recordedWalletAddress">
    /// The recorded <c>wrappedKeys[].walletAddress</c>, verbatim, which a v2 wrap is bound to. Null means
    /// <paramref name="walletAddress"/>.
    /// </param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <exception cref="ArgumentException">An unsupported wrap version, or a v2 wrap without a group or KEM algorithm.</exception>
    public async Task<byte[]> DecryptPayloadAsync(
        string walletAddress,
        byte[] encryptedPayload,
        string? wrapAlgorithm,
        int? keyVersion,
        int? wrapVersion,
        string? groupId,
        string? recordedWalletAddress,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(walletAddress))
            throw new ArgumentException("Wallet address cannot be empty", nameof(walletAddress));
        if (encryptedPayload == null || encryptedPayload.Length == 0)
            throw new ArgumentException("Encrypted payload cannot be empty", nameof(encryptedPayload));

        var isV2 = IsWrapV2(wrapVersion, wrapAlgorithm, groupId);

        try
        {
            var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, cancellationToken);
            if (wallet == null)
            {
                throw new InvalidOperationException($"Wallet {walletAddress} not found");
            }

            if (isV2)
            {
                return await UnwrapV2Async(
                    wallet, encryptedPayload, wrapAlgorithm!, keyVersion, groupId!,
                    recordedWalletAddress ?? walletAddress, cancellationToken);
            }

            byte[] privateKey;
            string algorithm;
            if (UsesEnvelopeKey(wallet, wrapAlgorithm, keyVersion))
            {
                var key = await _envelopeKeys.GetPrivateAsync(wallet.Address, keyVersion ?? 1, cancellationToken);
                privateKey = key.PrivateKey;
                algorithm = key.Algorithm;
            }
            else
            {
                privateKey = await _keyManagement.DecryptPrivateKeyAsync(
                    wallet.EncryptedPrivateKey,
                    wallet.EncryptionKeyId);
                algorithm = wallet.Algorithm;
            }

            try
            {
                var decryptedPayload = await _transactionService.DecryptPayloadAsync(
                    encryptedPayload, privateKey, algorithm);

                _logger.LogInformation("Decrypted payload for wallet {Address}", walletAddress);
                return decryptedPayload;
            }
            finally
            {
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
            }
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to decrypt payload for wallet {Address}", walletAddress);
            throw;
        }
    }

    /// <summary>
    /// Classifies a recorded wrap's version: false for v1 (absent or 1), true for v2. Refuses any other
    /// version, and a v2 wrap missing its group or recorded under a non-KEM algorithm.
    /// </summary>
    internal static bool IsWrapV2(int? wrapVersion, string? wrapAlgorithm, string? groupId)
    {
        if (wrapVersion is null or 1)
            return false;

        if (wrapVersion != Sorcha.Cryptography.Core.PayloadKeyWrap.Version2)
            throw new ArgumentException($"Unsupported wrap version {wrapVersion}.", nameof(wrapVersion));

        if (string.IsNullOrEmpty(wrapAlgorithm)
            || !Sorcha.Cryptography.Utilities.AlgorithmRegistry.TryResolve(wrapAlgorithm, out var recorded)
            || !Sorcha.Cryptography.Utilities.EncryptionKeyBinding.IsKemOnly(recorded))
        {
            throw new ArgumentException(
                "A version 2 wrap is made to a key-encapsulation key; the recorded algorithm must be one.",
                nameof(wrapVersion));
        }

        if (string.IsNullOrEmpty(groupId))
            throw new ArgumentException("A version 2 wrap is bound to its disclosure group; the group id is required.", nameof(groupId));

        return true;
    }

    /// <summary>
    /// Opens a v2 wrap with the wallet's envelope-encryption key (or, for a standalone ML-KEM-768
    /// wallet, its own key). The private key is zeroed on every path.
    /// </summary>
    private async Task<byte[]> UnwrapV2Async(
        WalletEntity wallet,
        byte[] wrapped,
        string wrapAlgorithm,
        int? keyVersion,
        string groupId,
        string recordedWalletAddress,
        CancellationToken cancellationToken)
    {
        byte[] privateKey;
        if (UsesEnvelopeKey(wallet, wrapAlgorithm, keyVersion))
        {
            var key = await _envelopeKeys.GetPrivateAsync(wallet.Address, keyVersion ?? 1, cancellationToken);
            privateKey = key.PrivateKey;
        }
        else
        {
            privateKey = await _keyManagement.DecryptPrivateKeyAsync(wallet.EncryptedPrivateKey, wallet.EncryptionKeyId);
        }

        try
        {
            var result = Sorcha.Cryptography.Core.PayloadKeyWrap.UnwrapV2(
                _kem, wrapped, privateKey, groupId, recordedWalletAddress);
            if (!result.IsSuccess || result.Value is null)
                throw new InvalidOperationException($"Failed to unwrap payload key: {result.Status}");

            _logger.LogInformation("Unwrapped a v2 payload key for wallet {Address}", wallet.Address);
            return result.Value;
        }
        finally
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(privateKey);
        }
    }

    /// <summary>
    /// True when a wrap recorded as <paramref name="wrapAlgorithm"/> is opened with the wallet's
    /// envelope-encryption key rather than its primary key. See <see cref="DecryptPayloadAsync(string, byte[], string?, int?, CancellationToken)"/>.
    /// </summary>
    internal static bool UsesEnvelopeKey(WalletEntity wallet, string? wrapAlgorithm, int? keyVersion)
    {
        if (wrapAlgorithm is null)
        {
            // Legacy: no recorded algorithm means the wallet's own key. A key version names an
            // envelope-encryption key, which a legacy request cannot be asking for.
            if (keyVersion is not null)
                throw new ArgumentException("A key version applies only to a key-encapsulation wrap.", nameof(keyVersion));
            return false;
        }

        var recorded = Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(wrapAlgorithm);
        var own = Sorcha.Cryptography.Utilities.AlgorithmRegistry.Resolve(wallet.Algorithm);

        if (Sorcha.Cryptography.Utilities.EncryptionKeyBinding.IsKemOnly(recorded))
        {
            // A standalone KEM wallet: its primary key is the key the wrap was made to.
            return !(own.Network == recorded.Network);
        }

        // Not a KEM wrap: refuse a key version rather than ignore it.
        if (keyVersion is not null)
            throw new ArgumentException(
                $"A key version applies only to a key-encapsulation wrap, not '{wrapAlgorithm}'.", nameof(keyVersion));

        // A signing-only algorithm (ML-DSA, SLH-DSA) cannot have wrapped anything, even the wallet's own.
        if ((recorded.Purpose & Sorcha.Cryptography.Utilities.AlgorithmPurpose.KeyEncapsulation) == 0)
            throw new ArgumentException(
                $"'{wrapAlgorithm}' is a signature algorithm; no payload key can be wrapped to it.", nameof(wrapAlgorithm));

        if (recorded.Network != own.Network)
        {
            throw new ArgumentException(
                $"The wrap records algorithm '{wrapAlgorithm}', but wallet {wallet.Address} is "
                + $"{own.CanonicalName}; a legacy wrap can only have been made to the wallet's own key.",
                nameof(wrapAlgorithm));
        }

        return false;
    }

    /// <summary>
    /// Encrypts a payload for a recipient wallet
    /// </summary>
    /// <param name="recipientAddress">Recipient wallet address</param>
    /// <param name="payload">Payload bytes to encrypt</param>
    /// <param name="cancellationToken">Cancellation token</param>
    /// <returns>Encrypted payload</returns>
    public async Task<byte[]> EncryptPayloadAsync(
        string recipientAddress,
        byte[] payload,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(recipientAddress))
            throw new ArgumentException("Recipient address cannot be empty", nameof(recipientAddress));
        if (payload == null || payload.Length == 0)
            throw new ArgumentException("Payload cannot be empty", nameof(payload));

        try
        {
            var recipientWallet = await _repository.GetByAddressAsync(recipientAddress, false, false, false, cancellationToken);
            if (recipientWallet == null)
            {
                throw new InvalidOperationException($"Recipient wallet {recipientAddress} not found");
            }

            if (string.IsNullOrEmpty(recipientWallet.PublicKey))
            {
                throw new InvalidOperationException($"Recipient wallet {recipientAddress} has no public key");
            }

            // Get recipient's public key (stored as base64)
            var publicKey = Convert.FromBase64String(recipientWallet.PublicKey);

            // Encrypt payload
            var encryptedPayload = await _transactionService.EncryptPayloadAsync(
                payload, publicKey, recipientWallet.Algorithm);

            _logger.LogInformation("Encrypted payload for recipient {Address}", recipientAddress);
            return encryptedPayload;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to encrypt payload for recipient {Address}", recipientAddress);
            throw;
        }
    }
}
