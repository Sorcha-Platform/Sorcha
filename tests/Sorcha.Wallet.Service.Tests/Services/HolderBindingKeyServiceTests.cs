// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;
using WalletEntity = Sorcha.Wallet.Core.Domain.Entities.Wallet;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// Tests for HolderBindingKeyService (FR-022 through FR-027). Since SEC-016 D5 = A the binding key is
/// the one stored at slot 105 when the wallet was created or restored; these tests used to mock a
/// derivation from the wallet's primary key, which encoded the old behaviour.
/// </summary>
public class HolderBindingKeyServiceTests
{
    private readonly Mock<IWalletRepository> _repoMock = new();
    private readonly Mock<IPurposeKeyCustodian> _purposeKeysMock = new();
    private readonly HolderBindingKeyService _service;

    public HolderBindingKeyServiceTests()
    {
        _service = new HolderBindingKeyService(
            _repoMock.Object,
            _purposeKeysMock.Object,
            Mock.Of<ILogger<HolderBindingKeyService>>());
    }

    private void SetupStoredKey(byte[] privateKey, byte[] publicKey, string algorithm = "ES256")
    {
        // A fresh private-key copy per call: the service zeroes what it is given.
        _purposeKeysMock
            .Setup(p => p.GetAsync("ws1qtest123", SorchaDerivationPaths.CredentialHolderBinding, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PurposeKeyMaterial((byte[])privateKey.Clone(), publicKey, algorithm,
                SorchaDerivationPaths.CredentialHolderBinding, SorchaDerivationPaths.CredentialHolderBindingPath));
        _purposeKeysMock
            .Setup(p => p.GetPublicKeyAsync("ws1qtest123", SorchaDerivationPaths.CredentialHolderBinding, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PurposeKeyPublic(publicKey, algorithm,
                SorchaDerivationPaths.CredentialHolderBinding, SorchaDerivationPaths.CredentialHolderBindingPath));
    }

    private static WalletEntity CreateTestWallet(string algorithm = "ES256") => new()
    {
        Address = "ws1qtest123",
        EncryptedPrivateKey = "encrypted-key-data",
        EncryptionKeyId = "key-001",
        Algorithm = algorithm,
        Owner = "user-1",
        Tenant = "tenant-1",
        Name = "Test Wallet",
        PublicKey = Convert.ToBase64String(new byte[32])
    };

    [Fact]
    public async Task GetPublicJwkAsync_ReturnsDeterministicKey_AcrossCalls()
    {
        // Arrange
        var wallet = CreateTestWallet();
        var derivedPrivate = new byte[32];
        var derivedPublic = GenerateP256PublicKeyBytes();

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qtest123", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(derivedPrivate, derivedPublic);

        // Act — call twice
        var jwk1 = await _service.GetPublicJwkAsync("ws1qtest123");
        var jwk2 = await _service.GetPublicJwkAsync("ws1qtest123");

        // Assert — same key returned both times
        jwk1.GetRawText().Should().Be(jwk2.GetRawText());
        jwk1.GetProperty("kty").GetString().Should().Be("EC");
        jwk1.GetProperty("crv").GetString().Should().Be("P-256");
    }

    [Fact]
    public async Task GetPublicJwkAsync_ReadsTheHolderBindingContext()
    {
        // Arrange
        var wallet = CreateTestWallet();
        _repoMock.Setup(r => r.GetByAddressAsync("ws1qtest123", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(new byte[32], GenerateP256PublicKeyBytes());

        // Act
        await _service.GetPublicJwkAsync("ws1qtest123");

        // Assert — the stored key read is the holder-binding one (slot 105), and nothing else
        SorchaDerivationPaths.ResolvePath(SorchaDerivationPaths.CredentialHolderBinding).Should().EndWith("/105");
        _purposeKeysMock.Verify(p => p.GetPublicKeyAsync("ws1qtest123", SorchaDerivationPaths.CredentialHolderBinding, It.IsAny<CancellationToken>()), Times.Once,
            "a public-key read must not decrypt the private key");
        _purposeKeysMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetPublicJwkAsync_WalletNotFound_ThrowsKeyNotFoundException()
    {
        _repoMock.Setup(r => r.GetByAddressAsync("nonexistent", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WalletEntity?)null);

        var act = () => _service.GetPublicJwkAsync("nonexistent");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task SignKbJwtAsync_SignatureVerifies_AgainstPublicJwk()
    {
        // Arrange — use real P-256 keys for round-trip verification
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = ecdsa.ExportECPrivateKey();
        var publicKey = ecdsa.ExportSubjectPublicKeyInfo();

        var wallet = CreateTestWallet();

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qtest123", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(privateKey, publicKey);

        var signingInput = System.Text.Encoding.UTF8.GetBytes("test-kb-jwt-payload");

        // Act
        var (signature, algorithm) = await _service.SignKbJwtAsync("ws1qtest123", signingInput);

        // Assert — verify signature with the public key
        algorithm.Should().Be("ES256");
        signature.Should().NotBeEmpty();

        using var verifier = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        verifier.ImportSubjectPublicKeyInfo(publicKey, out _);
        verifier.VerifyData(signingInput, signature, HashAlgorithmName.SHA256).Should().BeTrue();
    }

    private static byte[] GenerateP256PublicKeyBytes()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }
}
