// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NBitcoin;
using Sorcha.Cryptography.Configuration;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Core.Data;
using Sorcha.Wallet.Core.Domain;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.Enums;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Portable;
using Sorcha.Wallet.Service.Services.Interfaces;

namespace Sorcha.Wallet.Service.Services.Implementation;

/// <summary>
/// Service for org-level HD key derivation. Provisions master keys,
/// derives user keys, rotates, and revokes.
/// </summary>
public class OrgKeyDerivationService : IOrgKeyDerivationService
{
    private readonly WalletDbContext _db;
    private readonly IOrgKeyProtectionProvider _protectionProvider;
    private readonly ICryptoModule _cryptoModule;
    private readonly IWalletUtilities _walletUtilities;
    private readonly IAddressRegistrationService _addressRegistration;
    private readonly IOptions<CryptographyDefaultsOptions> _cryptoDefaults;
    private readonly ILogger<OrgKeyDerivationService> _logger;

    /// <summary>
    /// Initialises a new instance of the <see cref="OrgKeyDerivationService"/> class.
    /// </summary>
    /// <param name="db">Wallet database context.</param>
    /// <param name="protectionProvider">Key protection provider for seed encryption.</param>
    /// <param name="cryptoModule">Cryptographic module for key generation.</param>
    /// <param name="walletUtilities">Wallet address utilities.</param>
    /// <param name="addressRegistration">Bloom filter fan-out for newly created local addresses (Feature 106 hook C).</param>
    /// <param name="cryptoDefaults">The configured algorithm for new keys (SEC-016).</param>
    /// <param name="logger">Logger instance.</param>
    public OrgKeyDerivationService(
        WalletDbContext db,
        IOrgKeyProtectionProvider protectionProvider,
        ICryptoModule cryptoModule,
        IWalletUtilities walletUtilities,
        IAddressRegistrationService addressRegistration,
        IOptions<CryptographyDefaultsOptions> cryptoDefaults,
        ILogger<OrgKeyDerivationService> logger)
    {
        _db = db ?? throw new ArgumentNullException(nameof(db));
        _protectionProvider = protectionProvider ?? throw new ArgumentNullException(nameof(protectionProvider));
        _cryptoModule = cryptoModule ?? throw new ArgumentNullException(nameof(cryptoModule));
        _walletUtilities = walletUtilities ?? throw new ArgumentNullException(nameof(walletUtilities));
        _addressRegistration = addressRegistration ?? throw new ArgumentNullException(nameof(addressRegistration));
        _cryptoDefaults = cryptoDefaults ?? throw new ArgumentNullException(nameof(cryptoDefaults));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<OrgMasterKeyProvisionResult> ProvisionMasterKeyAsync(
        string organizationId, string createdBy, string? algorithm = null, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(createdBy);

        // SEC-016: no hard-coded default. An explicit algorithm must still be a usable signing one.
        algorithm = AlgorithmRegistry.RequirePurpose(
            algorithm is null
                ? _cryptoDefaults.Value.ResolveSigningAlgorithm()
                : AlgorithmRegistry.Resolve(algorithm),
            AlgorithmPurpose.Sign).CanonicalName;

        var exists = await _db.OrgMasterKeys.AnyAsync(m => m.OrganizationId == organizationId, ct);
        if (exists)
        {
            throw new InvalidOperationException("Organisation already has a provisioned master key");
        }

        // Generate 24-word BIP39 mnemonic
        var mnemonic = new Mnemonic(Wordlist.English, WordCount.TwentyFour);
        var seed = mnemonic.DeriveSeed();

        // Derive master extended key for public key storage
        var masterKey = ExtKey.CreateFromSeed(seed);
        var masterPublicKey = masterKey.Neuter().ToString(Network.Main);

        // Encrypt seed at rest
        var (encryptedSeed, keyId) = await _protectionProvider.EncryptSeedAsync(seed, ct);

        var orgMasterKey = new OrgMasterKey
        {
            OrganizationId = organizationId,
            EncryptedSeed = encryptedSeed,
            ProtectionProvider = _protectionProvider.ProviderName,
            ProtectionKeyId = keyId,
            Algorithm = algorithm,
            MasterPublicKey = masterPublicKey,
            Status = OrgMasterKeyStatus.Active,
            CreatedBy = createdBy
        };

        _db.OrgMasterKeys.Add(orgMasterKey);
        await _db.SaveChangesAsync(ct);

        _logger.LogInformation("Provisioned master key for organisation {OrganizationId}", organizationId);

        return new OrgMasterKeyProvisionResult(
            organizationId,
            masterPublicKey,
            mnemonic.ToString(),
            algorithm);
    }

    /// <inheritdoc />
    public async Task<DerivedKeyResult> DeriveUserKeyAsync(
        string organizationId, string userId, uint departmentId, KeyUsage usage, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationId);
        ArgumentException.ThrowIfNullOrWhiteSpace(userId);

        // Find active org master key
        var masterKey = await _db.OrgMasterKeys
            .FirstOrDefaultAsync(m => m.OrganizationId == organizationId && m.Status == OrgMasterKeyStatus.Active, ct);

        if (masterKey is null)
        {
            throw new InvalidOperationException(
                $"No active master key found for organisation {organizationId}. Provision one first.");
        }

        // Build derivation path
        var path = DerivationPathBuilder.Build(
            Guid.Parse(organizationId), departmentId, Guid.Parse(userId), usage, 0);

        // Check if already derived (idempotent)
        var existingRecord = await _db.DerivedKeyRecords
            .FirstOrDefaultAsync(d => d.OrgMasterKeyId == masterKey.Id && d.DerivationPath == path, ct);

        if (existingRecord is not null)
        {
            return new DerivedKeyResult(
                existingRecord.Id,
                existingRecord.WalletAddress,
                existingRecord.DerivationPath,
                existingRecord.KeyUsage,
                existingRecord.KeyIndex,
                existingRecord.Status.ToString(),
                existingRecord.CustodyMode.ToString(),
                existingRecord.CreatedAt,
                IsNewlyCreated: false);
        }

        // Decrypt master seed
        var seed = await _protectionProvider.DecryptSeedAsync(masterKey.EncryptedSeed, masterKey.ProtectionKeyId, ct);

        byte[]? childPrivateKeyBytes = null;
        byte[]? privateKeyBytes = null;
        try
        {
            // Derive child key using NBitcoin BIP32
            var masterExtKey = ExtKey.CreateFromSeed(seed);
            var keyPath = new KeyPath(path.Replace("m/", ""));
            var childExtKey = masterExtKey.Derive(keyPath);

            // Extract the 32-byte private key seed from the derived key for key generation
            childPrivateKeyBytes = childExtKey.PrivateKey.ToBytes();

            // Generate the key pair from the derived seed using Sorcha crypto module
            // SEC-016: a new derived key uses the configured signing default (Ed25519 in Phase 1).
            var keyAlgorithm = _cryptoDefaults.Value.ResolveSigningAlgorithm();
            var keySetResult = await _cryptoModule.GenerateKeySetAsync(
                keyAlgorithm.Network, childPrivateKeyBytes, ct);

            if (!keySetResult.IsSuccess)
            {
                throw new InvalidOperationException(
                    $"Failed to generate {keyAlgorithm.CanonicalName} key from derived seed: {keySetResult.ErrorMessage}");
            }

            var keySet = keySetResult.Value;
            var publicKeyBytes = keySet.PublicKey.Key!;
            privateKeyBytes = keySet.PrivateKey.Key!;

            // Generate wallet address from public key
            var walletAddress = _walletUtilities.PublicKeyToWallet(
                publicKeyBytes, (byte)keyAlgorithm.Network);

            if (string.IsNullOrEmpty(walletAddress))
            {
                throw new InvalidOperationException("Failed to generate wallet address from derived public key");
            }

            // Encrypt the derived private key using the same protection provider as the master seed
            var encResult = await _protectionProvider.EncryptSeedAsync(privateKeyBytes, ct);
            var encryptedPrivateKey = encResult.EncryptedSeed;
            var encKeyId = encResult.KeyId;

            // Create wallet entity
            var wallet = new Core.Domain.Entities.Wallet
            {
                Address = walletAddress,
                EncryptedPrivateKey = Convert.ToBase64String(encryptedPrivateKey),
                EncryptionKeyId = encKeyId,
                Algorithm = keyAlgorithm.CanonicalName,
                Owner = userId,
                Tenant = organizationId,
                Name = $"Org-derived {usage} key",
                Description = $"Derived at path {path} for organisation {organizationId}",
                PublicKey = Convert.ToBase64String(publicKeyBytes),
                Status = WalletStatus.Active,
                CustodyMode = CustodyMode.Custodial
            };

            // Create derived key record. Assign Id explicitly — the Postgres column has
            // `defaultValueSql: gen_random_uuid()` which only fires at INSERT time, so the
            // in-memory `Id` would otherwise be Guid.Empty when we wire the FK below.
            // Without an explicit Id, EF inserts the Wallet first with DerivedKeyRecordId =
            // '00000000-...' and Postgres rejects it as FK_Wallets_DerivedKeyRecords_DerivedKeyRecordId.
            // Dormant pre-Feature 120 (no production flow exercised this path); surfaced
            // when Feature 120's IIssuanceKeyService.GetOrDeriveAsync started invoking it.
            var derivedKeyRecord = new DerivedKeyRecord
            {
                Id = Guid.NewGuid(),
                OrgMasterKeyId = masterKey.Id,
                OrganizationId = organizationId,
                UserId = userId,
                DepartmentId = departmentId,
                KeyUsage = usage,
                KeyIndex = 0,
                DerivationPath = path,
                WalletAddress = walletAddress,
                Status = DerivedKeyStatus.Active,
                CustodyMode = CustodyMode.Custodial
            };

            // Link wallet to derived key record via FK BEFORE adding to context — required
            // so EF's insert-order resolver sees the dependency and inserts DerivedKeyRecord
            // before Wallet.
            wallet.DerivedKeyRecordId = derivedKeyRecord.Id;

            _db.DerivedKeyRecords.Add(derivedKeyRecord);
            _db.Wallets.Add(wallet);

            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Derived {Usage} key for user {UserId} in organisation {OrganizationId} at path {Path}",
                usage, userId, organizationId, path);

            // Feature 106 hook C: announce the org-derived wallet address to all register bloom
            // filters. Fire-and-forget — bloom is a cache and its update must never fail the key
            // derivation transaction. Startup-rebuild reconciles any missed registrations.
            var derivedWalletAddress = walletAddress;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _addressRegistration.NotifyLocalAddressCreatedAsync(derivedWalletAddress, CancellationToken.None);
                }
                catch (Exception bloomEx)
                {
                    _logger.LogWarning(bloomEx,
                        "Bloom fan-out failed for org-derived address {Address}; startup rebuild will reconcile.",
                        derivedWalletAddress);
                }
            });

            return new DerivedKeyResult(
                derivedKeyRecord.Id,
                walletAddress,
                path,
                usage,
                0,
                DerivedKeyStatus.Active.ToString(),
                CustodyMode.Custodial.ToString(),
                derivedKeyRecord.CreatedAt);
        }
        finally
        {
            // Clear sensitive key material
            Array.Clear(seed);
            if (childPrivateKeyBytes is not null) Array.Clear(childPrivateKeyBytes);
            if (privateKeyBytes is not null) Array.Clear(privateKeyBytes);
        }
    }

    /// <inheritdoc />
    public async Task<DerivedKeyResult> RotateKeyAsync(string organizationId, Guid derivedKeyRecordId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationId);

        // Find the existing derived key record
        var oldRecord = await _db.DerivedKeyRecords
            .FirstOrDefaultAsync(d => d.Id == derivedKeyRecordId, ct);

        if (oldRecord is null)
        {
            throw new KeyNotFoundException($"Derived key record {derivedKeyRecordId} not found");
        }

        if (oldRecord.OrganizationId != organizationId)
        {
            throw new UnauthorizedAccessException("Key does not belong to this organisation");
        }

        if (oldRecord.Status != DerivedKeyStatus.Active)
        {
            throw new InvalidOperationException(
                $"Cannot rotate key with status {oldRecord.Status}. Only Active keys can be rotated.");
        }

        // Load the org master key
        var masterKey = await _db.OrgMasterKeys
            .FirstOrDefaultAsync(m => m.Id == oldRecord.OrgMasterKeyId, ct);

        if (masterKey is null)
        {
            throw new InvalidOperationException(
                $"Org master key {oldRecord.OrgMasterKeyId} not found for derived key record");
        }

        // Build new derivation path at incremented key index
        var newKeyIndex = oldRecord.KeyIndex + 1;
        var newPath = DerivationPathBuilder.Build(
            Guid.Parse(oldRecord.OrganizationId),
            oldRecord.DepartmentId,
            Guid.Parse(oldRecord.UserId),
            oldRecord.KeyUsage,
            newKeyIndex);

        // Decrypt master seed
        var seed = await _protectionProvider.DecryptSeedAsync(masterKey.EncryptedSeed, masterKey.ProtectionKeyId, ct);

        byte[]? childPrivateKeyBytes = null;
        byte[]? privateKeyBytes = null;
        try
        {
            // Derive child key using NBitcoin BIP32
            var masterExtKey = ExtKey.CreateFromSeed(seed);
            var keyPath = new KeyPath(newPath.Replace("m/", ""));
            var childExtKey = masterExtKey.Derive(keyPath);

            // Extract private key bytes for key generation
            childPrivateKeyBytes = childExtKey.PrivateKey.ToBytes();

            // Generate the key pair from the derived seed
            // SEC-016: a new derived key uses the configured signing default (Ed25519 in Phase 1).
            var keyAlgorithm = _cryptoDefaults.Value.ResolveSigningAlgorithm();
            var keySetResult = await _cryptoModule.GenerateKeySetAsync(
                keyAlgorithm.Network, childPrivateKeyBytes, ct);

            if (!keySetResult.IsSuccess)
            {
                throw new InvalidOperationException(
                    $"Failed to generate {keyAlgorithm.CanonicalName} key from derived seed: {keySetResult.ErrorMessage}");
            }

            var keySet = keySetResult.Value;
            var publicKeyBytes = keySet.PublicKey.Key!;
            privateKeyBytes = keySet.PrivateKey.Key!;

            // Generate wallet address from public key
            var walletAddress = _walletUtilities.PublicKeyToWallet(
                publicKeyBytes, (byte)keyAlgorithm.Network);

            if (string.IsNullOrEmpty(walletAddress))
            {
                throw new InvalidOperationException("Failed to generate wallet address from derived public key");
            }

            // Encrypt the derived private key
            var encResult = await _protectionProvider.EncryptSeedAsync(privateKeyBytes, ct);
            var encryptedPrivateKey = encResult.EncryptedSeed;
            var encKeyId = encResult.KeyId;

            // Mark the old record as Rotated
            oldRecord.Status = DerivedKeyStatus.Rotated;

            // Create new wallet entity
            var wallet = new Core.Domain.Entities.Wallet
            {
                Address = walletAddress,
                EncryptedPrivateKey = Convert.ToBase64String(encryptedPrivateKey),
                EncryptionKeyId = encKeyId,
                Algorithm = keyAlgorithm.CanonicalName,
                Owner = oldRecord.UserId,
                Tenant = oldRecord.OrganizationId,
                Name = $"Org-derived {oldRecord.KeyUsage} key (rotated)",
                Description = $"Rotated key derived at path {newPath} for organisation {oldRecord.OrganizationId}",
                PublicKey = Convert.ToBase64String(publicKeyBytes),
                Status = WalletStatus.Active,
                CustodyMode = CustodyMode.Custodial
            };

            // Create new derived key record
            var newRecord = new DerivedKeyRecord
            {
                OrgMasterKeyId = masterKey.Id,
                OrganizationId = oldRecord.OrganizationId,
                UserId = oldRecord.UserId,
                DepartmentId = oldRecord.DepartmentId,
                KeyUsage = oldRecord.KeyUsage,
                KeyIndex = newKeyIndex,
                DerivationPath = newPath,
                WalletAddress = walletAddress,
                Status = DerivedKeyStatus.Active,
                CustodyMode = CustodyMode.Custodial
            };

            _db.Wallets.Add(wallet);
            _db.DerivedKeyRecords.Add(newRecord);

            // Link wallet to derived key record
            wallet.DerivedKeyRecordId = newRecord.Id;

            await _db.SaveChangesAsync(ct);

            _logger.LogInformation(
                "Rotated {Usage} key for user {UserId} in organisation {OrganizationId} from index {OldIndex} to {NewIndex}",
                oldRecord.KeyUsage, oldRecord.UserId, oldRecord.OrganizationId, oldRecord.KeyIndex, newKeyIndex);

            // Feature 106 hook C: announce the new rotated address to all register bloom filters.
            var rotatedWalletAddress = walletAddress;
            _ = Task.Run(async () =>
            {
                try
                {
                    await _addressRegistration.NotifyLocalAddressCreatedAsync(rotatedWalletAddress, CancellationToken.None);
                }
                catch (Exception bloomEx)
                {
                    _logger.LogWarning(bloomEx,
                        "Bloom fan-out failed for rotated org-derived address {Address}; startup rebuild will reconcile.",
                        rotatedWalletAddress);
                }
            });

            return new DerivedKeyResult(
                newRecord.Id,
                walletAddress,
                newPath,
                oldRecord.KeyUsage,
                newKeyIndex,
                DerivedKeyStatus.Active.ToString(),
                CustodyMode.Custodial.ToString(),
                newRecord.CreatedAt);
        }
        finally
        {
            // Clear sensitive key material
            Array.Clear(seed);
            if (childPrivateKeyBytes is not null) Array.Clear(childPrivateKeyBytes);
            if (privateKeyBytes is not null) Array.Clear(privateKeyBytes);
        }
    }

    /// <inheritdoc />
    public async Task RevokeKeyAsync(string organizationId, Guid derivedKeyRecordId, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(organizationId);

        // Find the derived key record
        var record = await _db.DerivedKeyRecords
            .FirstOrDefaultAsync(d => d.Id == derivedKeyRecordId, ct);

        if (record is null)
        {
            throw new KeyNotFoundException($"Derived key record {derivedKeyRecordId} not found");
        }

        if (record.OrganizationId != organizationId)
        {
            throw new UnauthorizedAccessException("Key does not belong to this organisation");
        }

        if (record.Status == DerivedKeyStatus.Revoked)
        {
            throw new InvalidOperationException(
                $"Key {derivedKeyRecordId} is already revoked.");
        }

        // Mark as Revoked
        record.Status = DerivedKeyStatus.Revoked;
        record.RevokedAt = DateTime.UtcNow;

        // Lock the associated wallet
        var wallet = await _db.Wallets
            .FirstOrDefaultAsync(w => w.Address == record.WalletAddress, ct);

        if (wallet is not null)
        {
            wallet.Status = WalletStatus.Locked;
        }

        // A note on the DID side, per KeyUsage — because "revoke" here only changes the F083
        // DerivedKeyRecord/wallet state, never a published DID document:
        //
        //  * Identity keys are NOT published into any did:sorcha:org document and nothing in the
        //    codebase resolves or verifies against a KeyUsage.Identity key — so there is no DID
        //    revocation to publish and the DB revocation above is the whole of it. (The earlier
        //    "DID revocation service not yet implemented" TODO implied a missing publish step for a
        //    key that is never published in the first place.)
        //
        //  * VCIssuance keys ARE resolvable — but through a DIFFERENT subsystem (Feature 120/149:
        //    IssuanceKeyService + the Tenant OrgDidDocumentService). That org DID document is built
        //    from IssuanceKeyState (Active slots only), NOT from DerivedKeyRecord.Status. Revoking a
        //    VCIssuance key via THIS path marks the DerivedKeyRecord Revoked but leaves IssuanceKeyState
        //    Active, so the key stays in the published did.json and is still honoured by verifiers.
        //    That is a real "revoked-but-resolvable" inconsistency; the correct surface for a VCIssuance
        //    key is POST /api/v1/orgs/{orgId}/issuance-key/revoke, which republishes the DID document.
        //    Whether this endpoint should refuse VCIssuance keys or delegate to that pipeline is a
        //    design decision tracked separately — until then, warn loudly rather than fail silently.
        if (record.KeyUsage == KeyUsage.VCIssuance)
        {
            _logger.LogWarning(
                "VCIssuance key {DerivedKeyRecordId} for wallet {WalletAddress} was revoked via the F083 org-key "
                + "endpoint. This does NOT update the published org DID document — the key remains resolvable and "
                + "honoured by verifiers until it is revoked via the issuance-key endpoint "
                + "(POST /api/v1/orgs/{OrganizationId}/issuance-key/revoke). Revoke it there to drop it from did.json.",
                derivedKeyRecordId, record.WalletAddress, record.OrganizationId);
        }

        await _db.SaveChangesAsync(ct);

        _logger.LogInformation(
            "Revoked {Usage} key {DerivedKeyRecordId} for user {UserId} in organisation {OrganizationId}. Wallet {WalletAddress} locked.",
            record.KeyUsage, derivedKeyRecordId, record.UserId, record.OrganizationId, record.WalletAddress);
    }
}
