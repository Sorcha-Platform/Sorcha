// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Logging;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Interfaces;

namespace Sorcha.Wallet.Service.Services.Implementation;

/// <summary>
/// Manages the classical co-key for HAIP-facing credential issuance.
/// PQC-primary wallets sign with the classical key (ES256) stored under
/// <c>sorcha:haip-issuer-signing</c> when the wallet was created or restored (SEC-016 D5 = A);
/// classical-primary wallets use their primary key directly.
/// </summary>
public class HaipIssuerCoKeyService : IHaipIssuerCoKeyService
{
    private readonly IWalletRepository _repository;
    private readonly IKeyManagementService _keyManagement;
    private readonly IPurposeKeyCustodian _purposeKeys;
    private readonly ILogger<HaipIssuerCoKeyService> _logger;

    /// <summary>
    /// Initialises a new instance of the <see cref="HaipIssuerCoKeyService"/> class.
    /// </summary>
    public HaipIssuerCoKeyService(
        IWalletRepository repository,
        IKeyManagementService keyManagement,
        IPurposeKeyCustodian purposeKeys,
        ILogger<HaipIssuerCoKeyService> logger)
    {
        _purposeKeys = purposeKeys ?? throw new ArgumentNullException(nameof(purposeKeys));
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _keyManagement = keyManagement ?? throw new ArgumentNullException(nameof(keyManagement));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<(byte[] PrivateKey, byte[] PublicKey, string Algorithm)> GetSigningKeyForHaipIssuanceAsync(
        string walletAddress,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);

        var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, ct)
            ?? throw new KeyNotFoundException($"Wallet {walletAddress} not found");

        if (!wallet.HaipIssuer)
        {
            throw new InvalidOperationException(
                $"Wallet {walletAddress} lacks the HaipIssuer capability. " +
                "Set HaipIssuer=true before issuing HAIP-facing credentials.");
        }

        // If the primary algorithm is classical, use the primary key directly (FR-029)
        if (WalletAlgorithmClassification.ClassicalAlgorithms.Contains(wallet.Algorithm))
        {
            var masterKey = await _keyManagement.DecryptPrivateKeyAsync(
                wallet.EncryptedPrivateKey, wallet.EncryptionKeyId);
            var publicKey = Convert.FromBase64String(wallet.PublicKey!);

            _logger.LogInformation(
                "HAIP issuance for wallet {Address}: primary algorithm {Algorithm} is classical, using primary key",
                walletAddress, wallet.Algorithm);

            return (masterKey, publicKey, wallet.Algorithm);
        }

        // PQC primary: the classical co-key stored at create / restore (FR-030, SEC-016 D5 = A). Never
        // derived from the primary key, which for ML-DSA-65 is not a valid BIP32 seed (research F2).
        var coKey = await _purposeKeys.GetAsync(walletAddress, SorchaDerivationPaths.HaipIssuerSigning, ct);

        _logger.LogInformation(
            "HAIP issuance for wallet {Address}: PQC primary ({PrimaryAlg}), stored classical co-key ({CoKeyAlg})",
            walletAddress, wallet.Algorithm, coKey.Algorithm);

        return (coKey.PrivateKey, coKey.PublicKey, coKey.Algorithm);
    }
}
