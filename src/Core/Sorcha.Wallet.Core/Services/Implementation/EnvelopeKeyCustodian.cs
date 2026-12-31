// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.Enums;
using Sorcha.Wallet.Core.Domain.ValueObjects;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;

namespace Sorcha.Wallet.Core.Services.Implementation;

/// <summary>
/// Default <see cref="IEnvelopeKeyCustodian"/> (SEC-016 design §3.1).
/// </summary>
/// <remarks>
/// <para>
/// <b>Seed input.</b> The 64-byte BIP39 seed (<see cref="Mnemonic.DeriveBip39Seed"/>), BIP32-derived at
/// <see cref="SorchaDerivationPaths.EnvelopeEncryptionPath"/>, as every purpose key is
/// (<see cref="PurposeKeyCustodian"/>). The ML-KEM-768 key generation then expands that BIP32 key with
/// HKDF under <c>"Sorcha PQC key generation v1|ML-KEM-768"</c> (version 1) or <c>"…|kv&lt;n&gt;"</c>.
/// So the key differs from the signing key in slot, algorithm and HKDF info.
/// </para>
/// <para>
/// <b>Algorithm.</b> ML-KEM-768 is the only key-encapsulation-only algorithm in the registry, so it is
/// the only possible envelope algorithm today. Adding ML-KEM-1024 (D16) makes this a choice.
/// </para>
/// </remarks>
public sealed class EnvelopeKeyCustodian : IEnvelopeKeyCustodian
{
    /// <summary>The envelope-encryption algorithm (canonical name).</summary>
    public const string EnvelopeAlgorithm = "ML-KEM-768";

    private readonly IKeyManagementService _keyManagement;
    private readonly IWalletRepository _repository;
    private readonly ITransactionService _signer;
    private readonly ILogger<EnvelopeKeyCustodian> _logger;

    /// <summary>Creates the custodian.</summary>
    /// <param name="keyManagement">Derivation and private-key encryption.</param>
    /// <param name="repository">Where the keys are stored.</param>
    /// <param name="signer">
    /// Signs the binding digest with the wallet's primary key, pre-hashed: exactly
    /// <c>ICryptoModule.SignAsync(digest, network, key)</c>, which <c>EncryptionKeyBinding.VerifyAsync</c>
    /// verifies. The wallet's own transaction service, so the binding is signed the way the wallet
    /// signs everything else.
    /// </param>
    /// <param name="logger">Logger. Never given key material.</param>
    public EnvelopeKeyCustodian(
        IKeyManagementService keyManagement,
        IWalletRepository repository,
        ITransactionService signer,
        ILogger<EnvelopeKeyCustodian>? logger = null)
    {
        _keyManagement = keyManagement ?? throw new ArgumentNullException(nameof(keyManagement));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _signer = signer ?? throw new ArgumentNullException(nameof(signer));
        _logger = logger ?? NullLogger<EnvelopeKeyCustodian>.Instance;
    }

    /// <inheritdoc />
    public async Task<WalletEncryptionKey?> DeriveAsync(
        string walletAddress,
        string walletAlgorithm,
        byte[] walletPrivateKey,
        Mnemonic mnemonic,
        string? passphrase,
        string encryptionKeyId,
        int keyVersion = 1,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAlgorithm);
        ArgumentNullException.ThrowIfNull(walletPrivateKey);
        ArgumentNullException.ThrowIfNull(mnemonic);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionKeyId);
        ArgumentOutOfRangeException.ThrowIfLessThan(keyVersion, 1);

        // A wallet whose own key cannot sign (a standalone ML-KEM-768 wallet) cannot sign a binding,
        // and its primary key already is an encryption key. It gets no slot-110 key.
        var signer = AlgorithmRegistry.Resolve(walletAlgorithm);
        if ((signer.Purpose & AlgorithmPurpose.Sign) == 0)
        {
            _logger.LogInformation(
                "Wallet {Address} ({Algorithm}) cannot sign, so it holds no separate envelope-encryption key",
                walletAddress, signer.CanonicalName);
            return null;
        }

        var path = SorchaDerivationPaths.EnvelopeEncryptionPath;
        var seed = mnemonic.DeriveBip39Seed(passphrase);
        byte[]? kemPrivateKey = null;
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            (kemPrivateKey, var kemPublicKey) = await _keyManagement.DeriveEnvelopeKeyAtPathAsync(
                seed, new DerivationPath(path), keyVersion);
            if (kemPrivateKey is not { Length: > 0 } || kemPublicKey is not { Length: > 0 })
                throw new InvalidOperationException("Deriving the envelope-encryption key returned no key");

            // The statement, signed pre-hashed by the wallet's primary key: what EncryptionKeyBinding.VerifyAsync checks.
            var digest = EncryptionKeyBinding.ComputeDigest(walletAddress, EnvelopeAlgorithm, keyVersion, kemPublicKey);
            var binding = await _signer.SignTransactionAsync(
                digest, walletPrivateKey, signer.CanonicalName, isPreHashed: true);
            if (binding is not { Length: > 0 })
                throw new InvalidOperationException("Signing the encryption-key binding returned no signature");

            var (encrypted, keyId) = await _keyManagement.EncryptPrivateKeyAsync(kemPrivateKey, encryptionKeyId);

            _logger.LogInformation(
                "Derived envelope-encryption key v{KeyVersion} for wallet {Address} from its recovery phrase",
                keyVersion, walletAddress);

            return new WalletEncryptionKey
            {
                WalletAddress = walletAddress,
                Algorithm = EnvelopeAlgorithm,
                KeyVersion = keyVersion,
                DerivationPath = PurposeKeyCustodian.CanonicalPath(path),
                PublicKey = Convert.ToBase64String(kemPublicKey),
                EncryptedPrivateKey = encrypted,
                EncryptionKeyId = keyId,
                BindingSigningAlgorithm = signer.CanonicalName,
                BindingSignature = Convert.ToBase64String(binding),
                Status = EncryptionKeyStatus.Active,
                CreatedAt = DateTime.UtcNow
            };
        }
        finally
        {
            CryptographicOperations.ZeroMemory(seed);
            if (kemPrivateKey is not null)
                CryptographicOperations.ZeroMemory(kemPrivateKey);
        }
    }

    /// <inheritdoc />
    public async Task<EnvelopeKeyMaterial> GetPrivateAsync(
        string walletAddress,
        int keyVersion,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);

        var row = (await _repository.GetEncryptionKeysAsync(walletAddress, cancellationToken))
            .FirstOrDefault(k => k.KeyVersion == keyVersion && k.Status != EncryptionKeyStatus.Revoked)
            ?? throw new EncryptionKeyNotFoundException(walletAddress, keyVersion);

        var privateKey = await _keyManagement.DecryptPrivateKeyAsync(row.EncryptedPrivateKey, row.EncryptionKeyId);
        return new EnvelopeKeyMaterial(privateKey, row.Algorithm, row.KeyVersion);
    }

    /// <inheritdoc />
    public async Task<EnvelopeKeyPublic?> GetActiveAsync(
        string walletAddress,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);

        var row = (await _repository.GetEncryptionKeysAsync(walletAddress, cancellationToken))
            .Where(k => k.Status == EncryptionKeyStatus.Active)
            .OrderByDescending(k => k.KeyVersion)
            .FirstOrDefault();

        return row is null
            ? null
            : new EnvelopeKeyPublic(
                row.WalletAddress,
                row.Algorithm,
                row.KeyVersion,
                Convert.FromBase64String(row.PublicKey),
                row.BindingSigningAlgorithm,
                Convert.FromBase64String(row.BindingSignature));
    }
}
