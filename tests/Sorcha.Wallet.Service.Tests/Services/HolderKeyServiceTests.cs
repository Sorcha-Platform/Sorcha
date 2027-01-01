// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;
using WalletEntity = Sorcha.Wallet.Core.Domain.Entities.Wallet;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// Tests for <see cref="HolderKeyService"/> (Feature 114). Mirrors the
/// HolderBindingKeyService test pattern with citizen-holder-specific assertions
/// (slot 108 derivation path, JWK thumbprint helper, Redis cache integration).
/// </summary>
public sealed class HolderKeyServiceTests
{
    private readonly Mock<IWalletRepository> _repoMock = new();
    private readonly Mock<IPurposeKeyCustodian> _purposeKeysMock = new();
    private readonly IDistributedCache _cache = new MemoryDistributedCache(
        Options.Create(new MemoryDistributedCacheOptions()));
    private readonly HolderKeyService _service;

    public HolderKeyServiceTests()
    {
        _service = new HolderKeyService(
            _repoMock.Object,
            _purposeKeysMock.Object,
            Mock.Of<IEnvelopeKeyCustodian>(), // no envelope key: the legacy delivery-key path (SEC-016 PR 9)
            _cache,
            Mock.Of<ILogger<HolderKeyService>>());
    }

    private void SetupStoredKey(byte[] privateKey, byte[] publicKey, string algorithm)
    {
        // A fresh private-key copy per call: the service zeroes what it is given.
        _purposeKeysMock
            .Setup(p => p.GetAsync("ws1qcitizen1", SorchaDerivationPaths.CitizenHolder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PurposeKeyMaterial((byte[])privateKey.Clone(), publicKey, algorithm,
                SorchaDerivationPaths.CitizenHolder, SorchaDerivationPaths.CitizenHolderPath));
        _purposeKeysMock
            .Setup(p => p.GetPublicKeyAsync("ws1qcitizen1", SorchaDerivationPaths.CitizenHolder, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => new PurposeKeyPublic(publicKey, algorithm,
                SorchaDerivationPaths.CitizenHolder, SorchaDerivationPaths.CitizenHolderPath));
    }

    private static WalletEntity CreateTestWallet(string algorithm = "ES256") => new()
    {
        Address = "ws1qcitizen1",
        EncryptedPrivateKey = "encrypted-key-data",
        EncryptionKeyId = "key-001",
        Algorithm = algorithm,
        Owner = "citizen-1",
        Tenant = "tenant-1",
        Name = "Citizen Wallet",
        PublicKey = Convert.ToBase64String(new byte[32])
    };

    [Fact]
    public async Task GetHolderPublicJwkAsync_ReadsTheStoredSlot108Key()
    {
        // SEC-016 D5 = A: the holder key is the one stored at slot 108 at create / restore. (Was
        // GetHolderPublicJwkAsync_DerivesAtSlot108, which encoded derivation from the primary key.)
        var wallet = CreateTestWallet();
        _repoMock.Setup(r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(new byte[32], GenerateP256PublicKeyBytes(), "ES256");

        await _service.GetHolderPublicJwkAsync("ws1qcitizen1");

        SorchaDerivationPaths.ResolvePath(SorchaDerivationPaths.CitizenHolder).Should().EndWith("/108");
        _purposeKeysMock.Verify(p => p.GetPublicKeyAsync("ws1qcitizen1", SorchaDerivationPaths.CitizenHolder, It.IsAny<CancellationToken>()), Times.Once,
            "a public-key read must not decrypt the private key");
        _purposeKeysMock.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task GetHolderPublicJwkAsync_ReturnsP256Jwk_ForEs256Wallet()
    {
        SetupHappyPath(out _);

        var jwk = await _service.GetHolderPublicJwkAsync("ws1qcitizen1");

        jwk.GetProperty("kty").GetString().Should().Be("EC");
        jwk.GetProperty("crv").GetString().Should().Be("P-256");
        jwk.GetProperty("x").GetString().Should().NotBeNullOrEmpty();
        jwk.GetProperty("y").GetString().Should().NotBeNullOrEmpty();
    }

    [Fact]
    public async Task GetHolderPublicJwkAsync_DeterministicAcrossCalls_FromCache()
    {
        SetupHappyPath(out _);

        var jwk1 = await _service.GetHolderPublicJwkAsync("ws1qcitizen1");
        var jwk2 = await _service.GetHolderPublicJwkAsync("ws1qcitizen1");

        jwk1.GetRawText().Should().Be(jwk2.GetRawText());

        // Repository hit only once due to cache
        _repoMock.Verify(
            r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task GetHolderPublicJwkAsync_WalletNotFound_ThrowsKeyNotFoundException()
    {
        _repoMock.Setup(r => r.GetByAddressAsync("ghost", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WalletEntity?)null);

        var act = () => _service.GetHolderPublicJwkAsync("ghost");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task SignAsync_SignatureVerifiesAgainstPublicJwk_RoundTrip()
    {
        // Use real P-256 keys for an end-to-end round-trip
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var privateKey = ecdsa.ExportECPrivateKey();
        var publicKey = ecdsa.ExportSubjectPublicKeyInfo();

        var wallet = CreateTestWallet();

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(privateKey, publicKey, "ES256");

        var signingInput = System.Text.Encoding.UTF8.GetBytes("delegation-credential-payload");

        var (signature, algorithm) = await _service.SignAsync("ws1qcitizen1", signingInput);

        algorithm.Should().Be("ES256");
        signature.Should().NotBeEmpty();

        using var verifier = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        verifier.ImportSubjectPublicKeyInfo(publicKey, out _);
        verifier.VerifyData(signingInput, signature, HashAlgorithmName.SHA256).Should().BeTrue();
    }

    [Fact]
    public async Task GetHolderJwkThumbprintAsync_Returns43CharBase64Url()
    {
        SetupHappyPath(out _);

        var thumbprint = await _service.GetHolderJwkThumbprintAsync("ws1qcitizen1");

        thumbprint.Should().HaveLength(43, because: "SHA-256 → 32 bytes → 43 base64url chars");
        thumbprint.Should().MatchRegex("^[A-Za-z0-9_-]+$",
            because: "thumbprint must be base64url-encoded with no padding");
    }

    [Fact]
    public async Task GetHolderJwkThumbprintAsync_DeterministicAcrossCalls()
    {
        SetupHappyPath(out _);

        var t1 = await _service.GetHolderJwkThumbprintAsync("ws1qcitizen1");
        var t2 = await _service.GetHolderJwkThumbprintAsync("ws1qcitizen1");

        t1.Should().Be(t2);
    }

    [Fact]
    public async Task SignAsync_NullSigningInput_Throws()
    {
        var act = () => _service.SignAsync("ws1qcitizen1", null!);

        await act.Should().ThrowAsync<ArgumentNullException>();
    }

    [Fact]
    public async Task GetHolderPublicJwkAsync_EmptyWalletAddress_Throws()
    {
        var act = () => _service.GetHolderPublicJwkAsync("");

        await act.Should().ThrowAsync<ArgumentException>();
    }

    // ---- Feature 137: GetDeliveryKeysAsync ----

    [Fact]
    public async Task GetDeliveryKeysAsync_ReturnsHolderJwk_WalletPublicKey_AndMappedAlgorithm()
    {
        SetupHappyPath(out _);

        var keys = await _service.GetDeliveryKeysAsync("ws1qcitizen1");

        keys.WalletAddress.Should().Be("ws1qcitizen1");
        keys.EncryptionPublicKey.Should().Be(Convert.ToBase64String(new byte[32]),
            because: "the AEAD envelope wraps to the wallet's own primary public key");
        keys.Algorithm.Should().Be("NISTP256", because: "an ES256 wallet maps to the NISTP256 delivery vocabulary");
        keys.HolderJwk.GetProperty("kty").GetString().Should().Be("EC");
    }

    [Fact]
    public async Task GetDeliveryKeysAsync_Ed25519Wallet_MapsAlgorithmToEd25519()
    {
        var wallet = CreateTestWallet(algorithm: "ED25519");
        _repoMock.Setup(r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(new byte[32], new byte[32], "ED25519");

        var keys = await _service.GetDeliveryKeysAsync("ws1qcitizen1");

        keys.Algorithm.Should().Be("ED25519");
        keys.HolderJwk.GetProperty("kty").GetString().Should().Be("OKP");
    }

    [Fact]
    public async Task GetDeliveryKeysAsync_WalletNotFound_ThrowsKeyNotFound()
    {
        _repoMock.Setup(r => r.GetByAddressAsync("ghost", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WalletEntity?)null);

        var act = () => _service.GetDeliveryKeysAsync("ghost");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    [Fact]
    public async Task GetDeliveryKeysAsync_WalletWithoutPublicKey_ThrowsKeyNotFound()
    {
        var wallet = CreateTestWallet();
        wallet.PublicKey = null;
        _repoMock.Setup(r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(new byte[32], GenerateP256PublicKeyBytes(), "ES256");

        var act = () => _service.GetDeliveryKeysAsync("ws1qcitizen1");

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }

    private void SetupHappyPath(out byte[] derivedPublic)
    {
        var wallet = CreateTestWallet();
        derivedPublic = GenerateP256PublicKeyBytes();

        _repoMock.Setup(r => r.GetByAddressAsync("ws1qcitizen1", false, false, false, It.IsAny<CancellationToken>()))
            .ReturnsAsync(wallet);
        SetupStoredKey(new byte[32], derivedPublic, "ES256");
    }

    private static byte[] GenerateP256PublicKeyBytes()
    {
        using var ecdsa = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        return ecdsa.ExportSubjectPublicKeyInfo();
    }
}
