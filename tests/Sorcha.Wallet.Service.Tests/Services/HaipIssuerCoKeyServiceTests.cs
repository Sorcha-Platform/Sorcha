// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Domain.ValueObjects;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;
using WalletEntity = Sorcha.Wallet.Core.Domain.Entities.Wallet;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// Tests for HaipIssuerCoKeyService (FR-028 through FR-034).
/// </summary>
public class HaipIssuerCoKeyServiceTests
{
    private readonly Mock<IWalletRepository> _repoMock = new();
    private readonly Mock<IKeyManagementService> _keyMgmtMock = new();
    private readonly Mock<IPurposeKeyCustodian> _purposeKeysMock = new();
    private readonly HaipIssuerCoKeyService _service;

    public HaipIssuerCoKeyServiceTests()
    {
        _service = new HaipIssuerCoKeyService(
            _repoMock.Object,
            _keyMgmtMock.Object,
            _purposeKeysMock.Object,
            Mock.Of<ILogger<HaipIssuerCoKeyService>>());
    }

    private static WalletEntity CreateTestWallet(string algorithm = "ES256", bool haipIssuer = true) => new()
    {
        Address = "ws1qissuer1",
        EncryptedPrivateKey = "encrypted-key-data",
        EncryptionKeyId = "key-001",
        Algorithm = algorithm,
        Owner = "user-1",
        Tenant = "tenant-1",
        Name = "Issuer Wallet",
        PublicKey = Convert.ToBase64String(new byte[32]),
        HaipIssuer = haipIssuer
    };

    [Fact]
    public async Task ClassicalPrimaryWallet_WithHaipIssuerFlag_UsesPrimaryKeyDirectly()
    {
        // FR-029: Classical primary wallet uses its own key, no derivation
        var masterKey = new byte[64];
        var wallet = CreateTestWallet(algorithm: "ES256", haipIssuer: true);

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qissuer1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        _keyMgmtMock.Setup(k => k.DecryptPrivateKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(masterKey);

        var (privateKey, _, algorithm) = await _service.GetSigningKeyForHaipIssuanceAsync("ws1qissuer1");

        algorithm.Should().Be("ES256");
        privateKey.Should().BeEquivalentTo(masterKey);

        // Neither a derivation nor a stored purpose key: the primary key IS the issuing key.
        _keyMgmtMock.Verify(k =>
            k.DeriveKeyAtPathAsync(It.IsAny<byte[]>(), It.IsAny<DerivationPath>(), It.IsAny<string>()),
            Times.Never);
        _purposeKeysMock.Verify(p => p.GetAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task PqcPrimaryWallet_WithHaipIssuerFlag_SignsWithTheStoredClassicalCoKey()
    {
        // FR-030 + SEC-016 D5 = A: a PQC wallet's classical co-key is the one stored at slot 106 when
        // the wallet was created or restored. It is NOT derived from the primary key, which for
        // ML-DSA-65 is a 4,032-byte key NBitcoin refuses as a BIP32 seed (research F2).
        // (Replaces PqcPrimaryWallet_WithHaipIssuerFlag_DerivesClassicalCoKey, which encoded the old
        // derive-from-the-leaf behaviour.)
        var storedPrivate = new byte[32];
        var storedPublic = new byte[64];
        var wallet = CreateTestWallet(algorithm: "ML-DSA-65", haipIssuer: true);

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qissuer1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        _purposeKeysMock
            .Setup(p => p.GetAsync("ws1qissuer1", SorchaDerivationPaths.HaipIssuerSigning, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PurposeKeyMaterial(storedPrivate, storedPublic, "ES256",
                SorchaDerivationPaths.HaipIssuerSigning, SorchaDerivationPaths.HaipIssuerSigningPath));

        var (privateKey, publicKey, algorithm) = await _service.GetSigningKeyForHaipIssuanceAsync("ws1qissuer1");

        algorithm.Should().Be("ES256", "the stored HAIP co-key is ES256");
        privateKey.Should().BeSameAs(storedPrivate);
        publicKey.Should().BeSameAs(storedPublic);
        _keyMgmtMock.Verify(k =>
            k.DeriveKeyAtPathAsync(It.IsAny<byte[]>(), It.IsAny<DerivationPath>(), It.IsAny<string>()),
            Times.Never, "a purpose key is never derived from the primary key");
        _keyMgmtMock.Verify(k => k.DecryptPrivateKeyAsync(It.IsAny<string>(), It.IsAny<string>()),
            Times.Never, "the PQC primary key is not touched to issue a HAIP credential");
    }

    [Fact]
    public async Task PqcPrimaryWallet_WithoutHaipIssuerFlag_RefusesWithCapabilityError()
    {
        // FR-034: Missing HaipIssuer capability → clear error
        var wallet = CreateTestWallet(algorithm: "ML-DSA-65", haipIssuer: false);

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qissuer1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);

        var act = () => _service.GetSigningKeyForHaipIssuanceAsync("ws1qissuer1");

        var ex = await act.Should().ThrowAsync<InvalidOperationException>();
        ex.Which.Message.Should().Contain("HaipIssuer");
    }

    [Fact]
    public async Task Ed25519PrimaryWallet_WithHaipIssuerFlag_UsesPrimaryKeyDirectly()
    {
        // FR-029: Ed25519 is classical — use primary key
        var masterKey = new byte[64];
        var wallet = CreateTestWallet(algorithm: "ED25519", haipIssuer: true);

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qissuer1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        _keyMgmtMock.Setup(k => k.DecryptPrivateKeyAsync(It.IsAny<string>(), It.IsAny<string>()))
            .ReturnsAsync(masterKey);

        var (_, _, algorithm) = await _service.GetSigningKeyForHaipIssuanceAsync("ws1qissuer1");

        algorithm.Should().Be("ED25519");
        _keyMgmtMock.Verify(k =>
            k.DeriveKeyAtPathAsync(It.IsAny<byte[]>(), It.IsAny<DerivationPath>(), It.IsAny<string>()),
            Times.Never);
    }

    [Fact]
    public async Task WalletNotFound_ThrowsKeyNotFoundException()
    {
        _repoMock.Setup(r => r.GetByAddressAsync("nonexistent", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WalletEntity?)null);

        var act = () => _service.GetSigningKeyForHaipIssuanceAsync("nonexistent");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }
}
