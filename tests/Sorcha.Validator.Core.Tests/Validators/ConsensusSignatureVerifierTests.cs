// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Validator.Core.Validators;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;

namespace Sorcha.Validator.Core.Tests.Validators;

/// <summary>
/// SEC-016 PR 11a: consensus signatures (docket proposer, votes) are verified locally against the register's
/// roster, with the real <see cref="CryptoModule"/>.
/// </summary>
public class ConsensusSignatureVerifierTests
{
    private static readonly CryptoModule Crypto = new();
    private readonly ConsensusSignatureVerifier _verifier = new(Crypto);

    /// <summary>Every enabled signing algorithm the registry knows — not a hand-picked list.</summary>
    public static TheoryData<WalletNetworks> RegistrySigningAlgorithms()
    {
        var data = new TheoryData<WalletNetworks>();
        foreach (var descriptor in AlgorithmRegistry.All
                     .Where(d => (d.Purpose & AlgorithmPurpose.Sign) != 0 && d.Status != AlgorithmStatus.Disabled))
        {
            data.Add(descriptor.Network);
        }

        return data;
    }

    [Fact]
    public void RegistrySigningAlgorithms_CoversEverySignatureAlgorithmName()
    {
        // The theory below is only a proof for every algorithm if it really enumerates every one.
        RegistrySigningAlgorithms().Select(row => AlgorithmMapper.ToAlgorithmName(row.Data))
            .Should().BeEquivalentTo(AlgorithmRegistry.SignatureAlgorithmNames);
    }

    [Theory]
    [MemberData(nameof(RegistrySigningAlgorithms))]
    public async Task SignedOverTheRawDocketDigest_ByARosterKey_Verifies(WalletNetworks network)
    {
        var signer = await SignerAsync(network);
        var hash = DocketHash();
        var signature = await SignAsync(signer, network, ConsensusSignatureVerifier.DocketDigest(hash)!);

        var result = await _verifier.VerifyAsync(
            AlgorithmMapper.ToAlgorithmName(network), signer.Public, signature,
            ConsensusSignatureVerifier.DocketDigest(hash), [Entry(signer.Public, network)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.Verified, result.Reason);
        result.RosterEntry!.DerivationContext.Should().Be(SorchaDerivationPaths.DocketSigning);
    }

    [Fact]
    public async Task WalletVerifyEndpointConvention_DoesNotVerify()
    {
        // Research F8: Wallet /verify SHA-256'd the UTF-8 bytes of the HEX hash. A signer that did the same
        // would sign different bytes from every docket signer — the digest is the raw 32 bytes of the hash.
        var signer = await SignerAsync(WalletNetworks.ED25519);
        var hash = DocketHash();
        var walletVerifyDigest = SHA256.HashData(Encoding.UTF8.GetBytes(hash));
        var signature = await SignAsync(signer, WalletNetworks.ED25519, walletVerifyDigest);

        var result = await _verifier.VerifyAsync(
            "ED25519", signer.Public, signature, ConsensusSignatureVerifier.DocketDigest(hash),
            [Entry(signer.Public, WalletNetworks.ED25519)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.InvalidSignature);
    }

    [Fact]
    public async Task FlippedSignatureByte_IsInvalid()
    {
        var (signer, hash, signature) = await SignedEd25519Async();
        signature[0] ^= 0xFF;

        var result = await Verify(signer, hash, signature, [Entry(signer.Public, WalletNetworks.ED25519)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.InvalidSignature);
    }

    [Fact]
    public async Task KeyNotOnTheRoster_IsRefused_EvenThoughItVerifies()
    {
        var (signer, hash, signature) = await SignedEd25519Async();
        var other = await SignerAsync(WalletNetworks.ED25519);

        var result = await Verify(signer, hash, signature, [Entry(other.Public, WalletNetworks.ED25519)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.NotOnRoster);
    }

    [Fact]
    public async Task BlueprintPublishKey_DoesNotPassAsADocketSigner()
    {
        // The roster is purpose-keyed (CLAUDE.md pattern 23): a node's publishing key is not its sealing key.
        var (signer, hash, signature) = await SignedEd25519Async();
        var publishing = Entry(signer.Public, WalletNetworks.ED25519, SorchaDerivationPaths.BlueprintPublish);

        var result = await Verify(signer, hash, signature, [publishing]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.NoRoster);
    }

    [Theory]
    [InlineData(ValidatorKeyStatus.Rotated)]
    [InlineData(ValidatorKeyStatus.Revoked)]
    [InlineData(ValidatorKeyStatus.Ejected)]
    public async Task InactiveRosterEntry_DoesNotSignALiveDocket(ValidatorKeyStatus status)
    {
        var (signer, hash, signature) = await SignedEd25519Async();
        var stale = Entry(signer.Public, WalletNetworks.ED25519);
        stale.Status = status;
        var someoneActive = Entry((await SignerAsync(WalletNetworks.ED25519)).Public, WalletNetworks.ED25519);

        var result = await Verify(signer, hash, signature, [stale, someoneActive]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.NotOnRoster);
    }

    [Fact]
    public async Task ClaimedAlgorithmDisagreesWithTheRosterEntry_IsRefused()
    {
        // Design §4.4: the roster entry says "this key signs under P-256"; a signature claiming Ed25519 under
        // that key is refused even though it would verify under Ed25519.
        var (signer, hash, signature) = await SignedEd25519Async();
        var mislabelled = Entry(signer.Public, WalletNetworks.NISTP256);

        var result = await Verify(signer, hash, signature, [mislabelled]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.AlgorithmDisagreesWithRoster);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("0")]
    [InlineData("BLS12-381")]
    [InlineData("ML-KEM-768")]
    [InlineData(" ED25519")]
    public async Task UnknownOrNonSigningAlgorithm_IsRefused(string? algorithm)
    {
        var (signer, hash, signature) = await SignedEd25519Async();

        var result = await _verifier.VerifyAsync(
            algorithm, signer.Public, signature, ConsensusSignatureVerifier.DocketDigest(hash),
            [Entry(signer.Public, WalletNetworks.ED25519)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.UnsupportedAlgorithm);
    }

    [Fact]
    public async Task UnderscoreAndAliasSpellings_ResolveThroughTheRegistry()
    {
        var signer = await SignerAsync(WalletNetworks.ML_DSA_65);
        var hash = DocketHash();
        var signature = await SignAsync(signer, WalletNetworks.ML_DSA_65, ConsensusSignatureVerifier.DocketDigest(hash)!);

        var result = await _verifier.VerifyAsync(
            "ML_DSA_65", signer.Public, signature, ConsensusSignatureVerifier.DocketDigest(hash),
            [Entry(signer.Public, WalletNetworks.ML_DSA_65)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.Verified, result.Reason);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NoRoster_IsRefused(bool empty)
    {
        var (signer, hash, signature) = await SignedEd25519Async();

        var result = await Verify(signer, hash, signature, empty ? [] : null);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.NoRoster);
    }

    [Fact]
    public async Task DigestThatIsNot32Bytes_IsMalformed()
    {
        var (signer, hash, signature) = await SignedEd25519Async();

        var result = await _verifier.VerifyAsync(
            "ED25519", signer.Public, signature, Encoding.UTF8.GetBytes(hash),
            [Entry(signer.Public, WalletNetworks.ED25519)]);

        result.Verdict.Should().Be(ConsensusSignatureVerdict.Malformed);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("not-hex-not-hex-not-hex-not-hex-not-hex-not-hex-not-hex-not-hex")]
    [InlineData("ab")]
    public void DocketDigest_OfSomethingThatIsNotA64CharacterHexHash_IsNull(string? hash) =>
        ConsensusSignatureVerifier.DocketDigest(hash).Should().BeNull();

    [Fact]
    public async Task EmptyKeyOrSignature_IsMalformed()
    {
        var (signer, hash, signature) = await SignedEd25519Async();
        var roster = new[] { Entry(signer.Public, WalletNetworks.ED25519) };

        (await _verifier.VerifyAsync("ED25519", [], signature, ConsensusSignatureVerifier.DocketDigest(hash), roster))
            .Verdict.Should().Be(ConsensusSignatureVerdict.Malformed);
        (await _verifier.VerifyAsync("ED25519", signer.Public, null, ConsensusSignatureVerifier.DocketDigest(hash), roster))
            .Verdict.Should().Be(ConsensusSignatureVerdict.Malformed);
    }

    private Task<ConsensusSignatureResult> Verify(
        Signer signer, string hash, byte[] signature, IEnumerable<ValidatorRosterEntry>? roster) =>
        _verifier.VerifyAsync("ED25519", signer.Public, signature, ConsensusSignatureVerifier.DocketDigest(hash), roster);

    private async Task<(Signer Signer, string Hash, byte[] Signature)> SignedEd25519Async()
    {
        var signer = await SignerAsync(WalletNetworks.ED25519);
        var hash = DocketHash();
        return (signer, hash, await SignAsync(signer, WalletNetworks.ED25519, ConsensusSignatureVerifier.DocketDigest(hash)!));
    }

    private static string DocketHash() => Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));

    private static ValidatorRosterEntry Entry(
        byte[] publicKey, WalletNetworks network, string context = SorchaDerivationPaths.DocketSigning) => new()
    {
        ValidatorId = "ws1-validator",
        PublicKey = Convert.ToBase64String(publicKey),
        Algorithm = SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(AlgorithmMapper.ToAlgorithmName(network)),
        DerivationContext = context,
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = DateTimeOffset.UtcNow,
    };

    private sealed record Signer(byte[] Public, byte[] Private);

    private static async Task<Signer> SignerAsync(WalletNetworks network)
    {
        var set = await Crypto.GenerateKeySetAsync(network);
        set.IsSuccess.Should().BeTrue(set.ErrorMessage);
        return new Signer(set.Value!.PublicKey.Key!, set.Value.PrivateKey.Key!);
    }

    private static async Task<byte[]> SignAsync(Signer signer, WalletNetworks network, byte[] digest)
    {
        var result = await Crypto.SignAsync(digest, (byte)network, signer.Private);
        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        return result.Value!;
    }
}
