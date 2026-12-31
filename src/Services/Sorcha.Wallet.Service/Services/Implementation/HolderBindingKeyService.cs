// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Interfaces;

namespace Sorcha.Wallet.Service.Services.Implementation;

/// <summary>
/// Signs with the per-wallet holder binding key under <c>sorcha:credential-holder-binding</c> for
/// KB-JWT signing in SD-JWT VC presentations. The key was derived from the recovery phrase and
/// stored when the wallet was created or restored (SEC-016 D5 = A).
/// </summary>
public class HolderBindingKeyService : IHolderBindingKeyService
{
    private readonly IWalletRepository _repository;
    private readonly IPurposeKeyCustodian _purposeKeys;
    private readonly ILogger<HolderBindingKeyService> _logger;

    /// <summary>
    /// Initialises a new instance of the <see cref="HolderBindingKeyService"/> class.
    /// </summary>
    public HolderBindingKeyService(
        IWalletRepository repository,
        IPurposeKeyCustodian purposeKeys,
        ILogger<HolderBindingKeyService> logger)
    {
        _repository = repository ?? throw new ArgumentNullException(nameof(repository));
        _purposeKeys = purposeKeys ?? throw new ArgumentNullException(nameof(purposeKeys));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<JsonElement> GetPublicJwkAsync(string walletAddress, CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);

        // Public half only: nothing is decrypted to build a JWK.
        var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, ct)
            ?? throw new KeyNotFoundException($"Wallet {walletAddress} not found");
        var key = await _purposeKeys.GetPublicKeyAsync(wallet.Address, SorchaDerivationPaths.CredentialHolderBinding, ct);
        var (publicKey, algorithm) = (key.PublicKey, key.Algorithm);

        _logger.LogInformation(
            "Read holder binding public key for wallet {Address} (algorithm: {Algorithm})",
            walletAddress, algorithm);

        return BuildJwk(publicKey, algorithm);
    }

    /// <inheritdoc />
    public async Task<(byte[] Signature, string Algorithm)> SignKbJwtAsync(
        string walletAddress,
        byte[] signingInput,
        CancellationToken ct = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentNullException.ThrowIfNull(signingInput);

        var (privateKey, _, algorithm) = await DeriveBindingKeyAsync(walletAddress, ct);

        byte[] signature;
        try
        {
            signature = SignWithKey(signingInput, privateKey, algorithm);
        }
        finally
        {
            CryptographicOperations.ZeroMemory(privateKey);
        }

        _logger.LogInformation(
            "Signed KB-JWT for wallet {Address} using holder binding key",
            walletAddress);

        return (signature, algorithm);
    }

    private async Task<(byte[] PrivateKey, byte[] PublicKey, string Algorithm)> DeriveBindingKeyAsync(
        string walletAddress, CancellationToken ct)
    {
        var wallet = await _repository.GetByAddressAsync(walletAddress, false, false, false, ct)
            ?? throw new KeyNotFoundException($"Wallet {walletAddress} not found");

        // SEC-016 D5 = A: the binding key stored at create / restore. HAIP 1.0 mandates classical
        // algorithms for holder binding (ES256, EdDSA), so a PQC-primary wallet's key is ES256; the
        // choice is made once, by WalletServicePurposeKeyPlan, and read back from the row.
        var key = await _purposeKeys.GetAsync(wallet.Address, SorchaDerivationPaths.CredentialHolderBinding, ct);
        return (key.PrivateKey, key.PublicKey, key.Algorithm);
    }

    private static JsonElement BuildJwk(byte[] publicKey, string algorithm)
    {
        var alg = algorithm.ToUpperInvariant();
        Dictionary<string, object> jwk;

        if (alg is "ED25519" or "EDDSA")
        {
            jwk = new Dictionary<string, object>
            {
                ["kty"] = "OKP",
                ["crv"] = "Ed25519",
                ["x"] = Base64Url.EncodeToString(publicKey)
            };
        }
        else if (alg is "ES256" or "P-256" or "P256" or "NIST-P256" or "NISTP256" or "ECDSA-P256")
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportSubjectPublicKeyInfo(publicKey, out _);
            var parameters = ecdsa.ExportParameters(includePrivateParameters: false);
            jwk = new Dictionary<string, object>
            {
                ["kty"] = "EC",
                ["crv"] = "P-256",
                ["x"] = Base64Url.EncodeToString(parameters.Q.X!),
                ["y"] = Base64Url.EncodeToString(parameters.Q.Y!)
            };
        }
        else
        {
            throw new NotSupportedException(
                $"Unsupported algorithm '{algorithm}' for holder binding key JWK. " +
                "Only Ed25519 and P-256 are supported for HAIP holder binding.");
        }

        return JsonSerializer.Deserialize<JsonElement>(JsonSerializer.Serialize(jwk));
    }

    private static byte[] SignWithKey(byte[] data, byte[] privateKey, string algorithm)
    {
        var alg = algorithm.ToUpperInvariant();

        if (alg is "ED25519" or "EDDSA")
        {
            return Sodium.PublicKeyAuth.SignDetached(data, privateKey);
        }

        if (alg is "ES256" or "P-256" or "P256" or "NIST-P256" or "NISTP256" or "ECDSA-P256")
        {
            using var ecdsa = ECDsa.Create();
            ecdsa.ImportECPrivateKey(privateKey, out _);
            return ecdsa.SignData(data, HashAlgorithmName.SHA256);
        }

        throw new NotSupportedException($"Unsupported holder binding key algorithm: {algorithm}");
    }

}
