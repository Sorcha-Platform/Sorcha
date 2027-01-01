// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 design §3.2: the statement binding a wallet's ML-KEM key to the wallet. Keys come from the
/// real <see cref="CryptoModule"/>; addresses from the real <see cref="WalletUtilities"/>.
/// </summary>
public class EncryptionKeyBindingTests
{
    private static readonly CryptoModule Crypto = new();

    public static TheoryData<WalletNetworks> Signers() => new()
    {
        WalletNetworks.ED25519,
        WalletNetworks.ML_DSA_65,
        WalletNetworks.SLH_DSA_128s,
    };

    private sealed record Party(string Address, WalletNetworks Network, byte[] SigningPrivate, byte[] SigningPublic, byte[] Kem);

    private static async Task<Party> NewPartyAsync(WalletNetworks network)
    {
        var signing = (await Crypto.GenerateKeySetAsync(network)).Value!;
        var kem = (await Crypto.GenerateKeySetAsync(WalletNetworks.ML_KEM_768)).Value!;
        var address = new WalletUtilities().PublicKeyToWallet(signing.PublicKey.Key!, (byte)network)!;
        return new Party(address, network, signing.PrivateKey.Key!, signing.PublicKey.Key!, kem.PublicKey.Key!);
    }

    private static Task<byte[]> SignAsync(Party signer, string address, byte[] kem, int keyVersion = 1) =>
        Task.FromResult(EncryptionKeyBinding.Sign(address, AlgorithmMapper.ToAlgorithmName(signer.Network),
            signer.SigningPrivate, "ML-KEM-768", keyVersion, kem));

    private static Task<EncryptionKeyBindingResult> VerifyAsync(
        string address, Party signer, byte[] kem, byte[] signature, int keyVersion = 1, string encryptionAlgorithm = "ML-KEM-768") =>
        Task.FromResult(EncryptionKeyBinding.Verify(address, AlgorithmMapper.ToAlgorithmName(signer.Network),
            signer.SigningPublic, encryptionAlgorithm, keyVersion, kem, signature));

    // ── The construction is pinned ────────────────────────────────────────────────────────────────

    [Fact]
    public void Digest_GoldenVector()
    {
        // The preimage is ledger contract: a change here re-binds every published key. Regenerate only
        // with a DomainTag bump.
        var kem = Enumerable.Range(0, 1184).Select(i => (byte)i).ToArray();

        var digest = EncryptionKeyBinding.ComputeDigest("ws1qexampleaddress", "ML-KEM-768", 1, kem);

        Convert.ToHexStringLower(digest).Should().Be(GoldenDigest);
    }

    // Pinned in SEC-016 PR 8, and cross-checked against an independent implementation of the documented
    // preimage (Python hashlib over tag 0x1F address 0x1F "ML-KEM-768" 0x1F "1" 0x1F key bytes).
    private const string GoldenDigest = "1fabe104c775fe1a2ec34fb459fe0484cbff1eb02ea57f62b1a4d420b6034717";

    [Theory]
    [InlineData("ML_KEM_768")]
    [InlineData("MLKEM768")]
    [InlineData("ml-kem-768")]
    public void Digest_IsTheSameForEveryRegistrySpellingOfTheAlgorithm(string spelling)
    {
        var kem = new byte[1184];
        EncryptionKeyBinding.ComputeDigest("ws1qaddr", spelling, 1, kem)
            .Should().Equal(EncryptionKeyBinding.ComputeDigest("ws1qaddr", "ML-KEM-768", 1, kem));
    }

    [Fact]
    public void Digest_DiffersForEveryField()
    {
        var kem = new byte[1184];
        var otherKem = new byte[1184];
        otherKem[^1] = 1;
        var baseline = EncryptionKeyBinding.ComputeDigest("ws1qaddr", "ML-KEM-768", 1, kem);

        EncryptionKeyBinding.ComputeDigest("ws1qadds", "ML-KEM-768", 1, kem).Should().NotEqual(baseline);
        EncryptionKeyBinding.ComputeDigest("ws1qaddr", "ML-KEM-768", 2, kem).Should().NotEqual(baseline);
        EncryptionKeyBinding.ComputeDigest("ws1qaddr", "ML-KEM-768", 1, otherKem).Should().NotEqual(baseline);
    }

    [Fact]
    public void Digest_RefusesAnAddressContainingTheSeparator()
    {
        var act = () => EncryptionKeyBinding.ComputeDigest("ws1q\u001Fx", "ML-KEM-768", 1, new byte[1184]);
        act.Should().Throw<ArgumentException>();
    }

    // ── Acceptance ────────────────────────────────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task AGenuineBinding_IsValid(WalletNetworks network)
    {
        var victim = await NewPartyAsync(network);
        var signature = await SignAsync(victim, victim.Address, victim.Kem);

        (await VerifyAsync(victim.Address, victim, victim.Kem, signature)).Should().Be(EncryptionKeyBindingResult.Valid);
    }

    // ── Refusals (research F9's shape, applied to encryption) ────────────────────────────────────

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task ASubstitutedKemKey_UnderTheVictimsGenuineSignature_IsRefused(WalletNetworks network)
    {
        var victim = await NewPartyAsync(network);
        var attacker = await NewPartyAsync(network);
        var genuine = await SignAsync(victim, victim.Address, victim.Kem);

        (await VerifyAsync(victim.Address, victim, attacker.Kem, genuine))
            .Should().Be(EncryptionKeyBindingResult.SignatureInvalid);
    }

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task AnAttackersSelfConsistentBinding_PublishedUnderTheVictimsAddress_IsRefused(WalletNetworks network)
    {
        // The attack a signature check alone cannot see: the attacker supplies THEIR signing key, THEIR
        // KEM key and a binding THEIR key signed over the VICTIM's address. Every signature verifies;
        // only the address check refuses it.
        var victim = await NewPartyAsync(network);
        var attacker = await NewPartyAsync(network);
        var forged = await SignAsync(attacker, victim.Address, attacker.Kem);

        (await VerifyAsync(victim.Address, attacker, attacker.Kem, forged))
            .Should().Be(EncryptionKeyBindingResult.SigningKeyDoesNotMatchAddress);
    }

    [Fact]
    public async Task ABindingReplayedOntoAnotherWallet_IsRefused()
    {
        var a = await NewPartyAsync(WalletNetworks.ED25519);
        var b = await NewPartyAsync(WalletNetworks.ED25519);
        var aBinding = await SignAsync(a, a.Address, a.Kem);

        (await VerifyAsync(b.Address, b, a.Kem, aBinding)).Should().Be(EncryptionKeyBindingResult.SignatureInvalid);
    }

    [Fact]
    public async Task AChangedKeyVersion_IsRefused()
    {
        var victim = await NewPartyAsync(WalletNetworks.ML_DSA_65);
        var v1 = await SignAsync(victim, victim.Address, victim.Kem, keyVersion: 1);

        (await VerifyAsync(victim.Address, victim, victim.Kem, v1, keyVersion: 2))
            .Should().Be(EncryptionKeyBindingResult.SignatureInvalid);
    }

    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    [InlineData("NO-SUCH-ALGORITHM")]
    public async Task ABindingToANonKemAlgorithm_IsRefused(string encryptionAlgorithm)
    {
        var victim = await NewPartyAsync(WalletNetworks.ED25519);

        (await VerifyAsync(victim.Address, victim, victim.Kem, new byte[64], encryptionAlgorithm: encryptionAlgorithm))
            .Should().Be(EncryptionKeyBindingResult.EncryptionAlgorithmNotAccepted);
    }

    [Fact]
    public async Task AKemKeyOfTheWrongLength_IsRefused()
    {
        var victim = await NewPartyAsync(WalletNetworks.ED25519);

        (await VerifyAsync(victim.Address, victim, new byte[32], new byte[64]))
            .Should().Be(EncryptionKeyBindingResult.EncryptionKeyWrongLength);
    }

    [Fact]
    public async Task AKemAlgorithmAsTheSigner_IsRefused()
    {
        var victim = await NewPartyAsync(WalletNetworks.ED25519);

        EncryptionKeyBinding.Verify(victim.Address, "ML-KEM-768", victim.SigningPublic,
                "ML-KEM-768", 1, victim.Kem, new byte[64])
            .Should().Be(EncryptionKeyBindingResult.SigningAlgorithmNotAccepted);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public async Task AKeyVersionBelowOne_IsMalformed(int keyVersion)
    {
        var victim = await NewPartyAsync(WalletNetworks.ED25519);

        (await VerifyAsync(victim.Address, victim, victim.Kem, new byte[64], keyVersion: keyVersion))
            .Should().Be(EncryptionKeyBindingResult.Malformed);
    }

    // ── Review finding A: an ordinary signature over the digest must never verify as a binding ─────

    [Theory]
    [MemberData(nameof(Signers))]
    public async Task AGenericSignatureOverTheDigestOrItsPreimage_DoesNotVerifyAsABinding(WalletNetworks network)
    {
        // What any sign endpoint produces: the crypto module's ordinary signature, over the digest
        // (prehashed) or over SHA-256 of the preimage (not prehashed: the digest again).
        var victim = await NewPartyAsync(network);
        var attacker = await NewPartyAsync(network);
        var digest = EncryptionKeyBinding.ComputeDigest(victim.Address, "ML-KEM-768", 1, attacker.Kem);

        var generic = (await Crypto.SignAsync(digest, (byte)network, victim.SigningPrivate)).Value!;

        (await VerifyAsync(victim.Address, victim, attacker.Kem, generic))
            .Should().Be(EncryptionKeyBindingResult.SignatureInvalid, "only a context signature is a binding");
    }

    [Fact]
    public async Task ANistP256Wallet_CannotBind()
    {
        var p256 = await NewPartyAsync(WalletNetworks.NISTP256);

        EncryptionKeyBinding.CanBind(AlgorithmRegistry.Resolve("NISTP256")).Should().BeFalse();
        var sign = () => EncryptionKeyBinding.Sign(p256.Address, "NISTP256", p256.SigningPrivate, "ML-KEM-768", 1, p256.Kem);
        sign.Should().Throw<ArgumentException>();
        (await VerifyAsync(p256.Address, p256, p256.Kem, new byte[64]))
            .Should().Be(EncryptionKeyBindingResult.SigningAlgorithmNotAccepted);
    }

    [Fact]
    public void ContextSignatures_Ed25519ctx_MatchesRfc8032TestVector()
    {
        // RFC 8032 §7.2, Ed25519ctx, context "foo": an independent check that Ed25519 binding
        // signatures are genuine Ed25519ctx, not pure Ed25519.
        var seed = Convert.FromHexString("0305334e381af78f141cb666f6199f57bc3495335a256a95bd2a55bf546663f6");
        var publicKey = Convert.FromHexString("dfc9425e4f968f7f0c29f0259cf5f9aed6851c2bb4ad8bfb860cfee0ab248292");
        var message = Convert.FromHexString("f726936d19c800494e3fdaff20b276a8");
        var expected = Convert.FromHexString(
            "55a4cc2f70a54e04288c5f4cd1e45a7bb520b36292911876cada7323198dd87a"
            + "8b36950b95130022907a7fb7c4e9b2d5f6cca685a587b4b21f4b888e4e7edb0d");

        ContextSignatures.Sign(WalletNetworks.ED25519, message, seed, "foo"u8.ToArray()).Value.Should().Equal(expected);
        ContextSignatures.Verify(WalletNetworks.ED25519, message, expected, publicKey, "foo"u8.ToArray()).Should().BeTrue();
        ContextSignatures.Verify(WalletNetworks.ED25519, message, expected, publicKey, "bar"u8.ToArray()).Should().BeFalse();
    }

    // ── Versioned KEM derivation (rotation, settled 2026-12-31) ──────────────────────────────────

    [Fact]
    public void KemVersion1_IsByteIdenticalToTheExistingDerivation_AndVersion2Differs()
    {
        var bip32Key = Enumerable.Range(1, 32).Select(i => (byte)i).ToArray();
        using var kem = new PqcEncapsulationProvider();

        var existing = kem.GenerateMlKem768KeyPair(bip32Key).Value.PublicKey.Key;
        var v1 = kem.GenerateMlKem768KeyPair(bip32Key, keyVersion: 1).Value.PublicKey.Key;
        var v2 = kem.GenerateMlKem768KeyPair(bip32Key, keyVersion: 2).Value.PublicKey.Key;

        v1.Should().Equal(existing);
        v2.Should().NotEqual(v1);
        kem.GenerateMlKem768KeyPair(bip32Key, keyVersion: 0).IsSuccess.Should().BeFalse();
    }
}
