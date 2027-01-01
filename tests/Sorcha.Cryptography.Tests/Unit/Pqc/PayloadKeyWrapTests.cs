// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc;

/// <summary>
/// SEC-016 design §3.3: wrap v2 for a disclosure group's payload key, and the legacy decrypt-only path.
/// </summary>
public class PayloadKeyWrapTests
{
    private const string GroupId = "4f2c9a0d6b1e83f7a5c2d9e0b4a61c7f38e5d2a9b0c6f1e4d7a3b8c5e2f9a016";
    private const string Wallet = "ws2qexampleaddressforwrapv2tests";

    private static (byte[] Public, byte[] Private) NewKemKey()
    {
        var keys = new PqcEncapsulationProvider().GenerateMlKem768KeyPair();
        keys.IsSuccess.Should().BeTrue();
        return (keys.Value!.PublicKey.Key!, keys.Value.PrivateKey.Key!);
    }

    [Fact]
    public void WrapV2_RoundTrips_AndAddsNoBytesOverV1()
    {
        var kem = new PqcEncapsulationProvider();
        var (pub, priv) = NewKemKey();
        var payloadKey = RandomNumberGenerator.GetBytes(32);

        var wrapped = PayloadKeyWrap.WrapV2(kem, pub, payloadKey, GroupId, Wallet);

        wrapped.IsSuccess.Should().BeTrue(wrapped.ErrorMessage);
        wrapped.Value!.Length.Should().Be(1160, "1088 KEM ciphertext + 24 nonce + 32 key + 16 tag, the same as v1");
        var opened = PayloadKeyWrap.UnwrapV2(kem, wrapped.Value, priv, GroupId, Wallet);
        opened.IsSuccess.Should().BeTrue(opened.ErrorMessage);
        opened.Value.Should().Equal(payloadKey);
    }

    [Fact]
    public void BuildInfoAndAssociatedData_AreTheDocumentedBytes()
    {
        // Golden: the construction is ledger contract (a v2 wrap on a ledger must open forever).
        Encoding.UTF8.GetString(PayloadKeyWrap.BuildInfo("g", "w")).Should().Be("sorcha:wrap:v2|g|w");
        Convert.ToHexString(PayloadKeyWrap.BuildAssociatedData("g", "w")).Should().Be("671F77");
        Convert.ToHexString(PayloadKeyWrap.BuildAssociatedData("grp", "ws2a")).Should().Be("6772701F77733261");
    }

    [Fact]
    public void WrapV2_IsExactlyHkdfOfTheKemSecret_ThenXChaChaWithTheGroupAndRecipientAsAad()
    {
        // Independent re-derivation of the specified construction from the primitives (.NET HKDF,
        // BouncyCastle ML-KEM, libsodium XChaCha20-Poly1305), not through PayloadKeyWrap: if the code
        // drifts from design §3.3 (another info, no AAD, the secret used directly), this fails.
        var kem = new PqcEncapsulationProvider();
        var (pub, priv) = NewKemKey();
        var payloadKey = RandomNumberGenerator.GetBytes(32);
        var wrapped = PayloadKeyWrap.WrapV2(kem, pub, payloadKey, GroupId, Wallet).Value!;

        var sharedSecret = kem.Decapsulate(wrapped[..1088], priv).Value!;
        var kek = HKDF.DeriveKey(HashAlgorithmName.SHA256, sharedSecret, 32, salt: [],
            info: Encoding.UTF8.GetBytes($"sorcha:wrap:v2|{GroupId}|{Wallet}"));
        var aad = Encoding.UTF8.GetBytes(GroupId).Concat(new byte[] { 0x1F }).Concat(Encoding.UTF8.GetBytes(Wallet)).ToArray();

        var opened = Sodium.SecretAeadXChaCha20Poly1305.Decrypt(wrapped[(1088 + 24)..], wrapped[1088..(1088 + 24)], kek, aad);

        opened.Should().Equal(payloadKey);
        var noAad = () => Sodium.SecretAeadXChaCha20Poly1305.Decrypt(wrapped[(1088 + 24)..], wrapped[1088..(1088 + 24)], kek, []);
        noAad.Should().Throw<Exception>("the group and recipient are authenticated");
        var secretAsKey = () => Sodium.SecretAeadXChaCha20Poly1305.Decrypt(wrapped[(1088 + 24)..], wrapped[1088..(1088 + 24)], sharedSecret, aad);
        secretAsKey.Should().Throw<Exception>("v2 never uses the KEM secret as the AEAD key directly");
    }

    [Theory]
    [InlineData("another-group", Wallet)]
    [InlineData(GroupId, "ws2qanotherrecipient")]
    [InlineData(GroupId, "WS2QEXAMPLEADDRESSFORWRAPV2TESTS")]
    public void UnwrapV2_RefusesAWrapMovedToAnotherGroupOrRecipient(string groupId, string wallet)
    {
        // Research F10: a wrapped key lifted into another group, or relabelled under another (or a
        // re-cased) recipient address, must not open.
        var kem = new PqcEncapsulationProvider();
        var (pub, priv) = NewKemKey();
        var wrapped = PayloadKeyWrap.WrapV2(kem, pub, RandomNumberGenerator.GetBytes(32), GroupId, Wallet).Value!;

        var opened = PayloadKeyWrap.UnwrapV2(kem, wrapped, priv, groupId, wallet);

        opened.IsSuccess.Should().BeFalse();
        opened.Status.Should().Be(CryptoStatus.DecryptionFailed);
    }

    [Fact]
    public async Task V1AndV2_DoNotOpenEachOther()
    {
        var kem = new PqcEncapsulationProvider();
        var (pub, priv) = NewKemKey();
        var payloadKey = RandomNumberGenerator.GetBytes(32);

        var v2 = PayloadKeyWrap.WrapV2(kem, pub, payloadKey, GroupId, Wallet).Value!;
        var v1 = (await kem.EncryptWithKemAsync(payloadKey, pub)).Value!;

        (await kem.DecryptWithKemAsync(v2, priv)).IsSuccess.Should().BeFalse("a v2 wrap is not the v1 construction");
        PayloadKeyWrap.UnwrapV2(kem, v1, priv, GroupId, Wallet).IsSuccess.Should().BeFalse("a v1 wrap is not v2");
        (await kem.DecryptWithKemAsync(v1, priv)).Value.Should().Equal(payloadKey, "v1 still opens (decrypt-only)");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void OpenWithKem_ZeroesTheSharedSecretAndTheKek(bool rightContext)
    {
        // Design §3.5 "gap to fix": the decapsulated secret, and now the KEK derived from it, are keys.
        var kem = new PqcEncapsulationProvider();
        var (pub, priv) = NewKemKey();
        var wrapped = PayloadKeyWrap.WrapV2(kem, pub, RandomNumberGenerator.GetBytes(32), GroupId, Wallet).Value!;
        byte[]? seenSecret = null;
        byte[]? seenKek = null;
        kem.ObserveZeroedForTests = (secret, kek) => { seenSecret = secret; seenKek = kek; };

        PayloadKeyWrap.UnwrapV2(kem, wrapped, priv, rightContext ? GroupId : "wrong", Wallet);

        seenSecret.Should().NotBeNull().And.HaveCount(32);
        seenSecret!.Should().OnlyContain(b => b == 0, "the decapsulated shared secret is zeroed after use");
        seenKek.Should().NotBeNull().And.HaveCount(32);
        seenKek!.Should().OnlyContain(b => b == 0, "the key-encryption key is zeroed after use");
    }

    [Theory]
    [InlineData("", Wallet)]
    [InlineData(GroupId, "")]
    public void WrapV2_RequiresItsContext(string groupId, string wallet)
    {
        var (pub, _) = NewKemKey();
        var act = () => PayloadKeyWrap.WrapV2(new PqcEncapsulationProvider(), pub, RandomNumberGenerator.GetBytes(32), groupId, wallet);
        act.Should().Throw<ArgumentException>();
    }

    [Fact]
    public void LegacyEnvelopeDecryptor_HasNoEncryptPath()
    {
        // Design §3.3: the classical conversion lives here DECRYPT-ONLY. A boundary-exempt file could
        // otherwise grow an encrypt method the classical-defaults gate would not see.
        var members = typeof(LegacyEnvelopeDecryptor)
            .GetMembers(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.Instance | BindingFlags.DeclaredOnly)
            .Select(m => m.Name)
            .ToList();

        members.Should().NotBeEmpty();
        members.Should().Contain(n => n.StartsWith("Decrypt", StringComparison.Ordinal));
        members.Should().NotContain(n => n.Contains("Encrypt", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Seal", StringComparison.OrdinalIgnoreCase)
            || n.StartsWith("Wrap", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.NISTP256)]
    public async Task ALegacyClassicalWrap_StillOpens_ThroughTheLegacyDecryptor(WalletNetworks network)
    {
        // B11: wraps already on a ledger (X25519 sealed box / P-256 ECIES) open forever.
        var crypto = new CryptoModule();
        var keys = (await crypto.GenerateKeySetAsync(network)).Value!;
        var payloadKey = RandomNumberGenerator.GetBytes(32);
        var wrapped = (await crypto.EncryptAsync(payloadKey, (byte)network, keys.PublicKey.Key!)).Value!;

        var opened = network == WalletNetworks.ED25519
            ? await LegacyEnvelopeDecryptor.DecryptEd25519SealedBoxAsync(wrapped, keys.PrivateKey.Key!)
            : await LegacyEnvelopeDecryptor.DecryptNistP256EciesAsync(wrapped, keys.PrivateKey.Key!);

        opened.IsSuccess.Should().BeTrue(opened.ErrorMessage);
        opened.Value.Should().Equal(payloadKey);
        (await crypto.DecryptAsync(wrapped, (byte)network, keys.PrivateKey.Key!)).Value.Should().Equal(payloadKey,
            "CryptoModule.DecryptAsync routes the classical arms to the same decryptor");
    }
}
