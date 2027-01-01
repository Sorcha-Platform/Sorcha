// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using FluentAssertions;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc.Acvp;

/// <summary>
/// ML-DSA-65 (FIPS 204) against NIST ACVP vectors (SEC-016 T019). Which cases run, and at which
/// layer, is decided by <see cref="AcvpClassifier"/>; the skips are listed by
/// <see cref="AcvpCoverageReportTests"/>. Provenance: <c>TestVectors/Nist/README.md</c>.
/// </summary>
public sealed class MlDsa65AcvpTests : IDisposable
{
    private readonly PqcSignatureProvider _provider = new();

    public void Dispose() => _provider.Dispose();

    public static TheoryData<int> KeyGenCases => AcvpClassifier.TcIds(AcvpVectorSet.MlDsaKeyGen, AcvpLayer.Primitive);
    public static TheoryData<int> SigGenWrapperCases => AcvpClassifier.TcIds(AcvpVectorSet.MlDsaSigGen, AcvpLayer.Wrapper);
    public static TheoryData<int> SigGenPrimitiveCases => AcvpClassifier.TcIds(AcvpVectorSet.MlDsaSigGen, AcvpLayer.Primitive);
    public static TheoryData<int> SigVerWrapperCases => AcvpClassifier.TcIds(AcvpVectorSet.MlDsaSigVer, AcvpLayer.Wrapper);
    public static TheoryData<int> SigVerPrimitiveCases => AcvpClassifier.TcIds(AcvpVectorSet.MlDsaSigVer, AcvpLayer.Primitive);

    // ---- keyGen -----------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(KeyGenCases))]
    public void KeyGen_FromSeed_MatchesAcvpPublicAndPrivateKey(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaKeyGen, tcId);
        c.GroupString("parameterSet").Should().Be("ML-DSA-65");

        var sk = MLDsaPrivateKeyParameters.FromSeed(MLDsaParameters.ml_dsa_65, c.PromptHex("seed"));

        sk.GetPublicKeyEncoded().Should().Equal(c.ExpectedHex("pk"), $"tcId {tcId} pk");
        sk.GetEncoded().Should().Equal(c.ExpectedHex("sk"), $"tcId {tcId} sk");
    }

    [Theory]
    [MemberData(nameof(KeyGenCases))]
    public void KeyGen_AcvpKeys_SignAndVerifyThroughWrapper(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaKeyGen, tcId);
        var pk = c.ExpectedHex("pk");
        var sk = c.ExpectedHex("sk");
        var message = Encoding.UTF8.GetBytes($"Sorcha ACVP keyGen tcId {tcId}");

        var signed = _provider.SignMlDsa65(message, sk);
        signed.IsSuccess.Should().BeTrue(signed.ErrorMessage);

        _provider.VerifyMlDsa65(message, signed.Value!, pk).Should().Be(CryptoStatus.Success);

        var tampered = (byte[])message.Clone();
        tampered[0] ^= 0x01;
        _provider.VerifyMlDsa65(tampered, signed.Value!, pk).Should().Be(CryptoStatus.InvalidSignature);
    }

    // ---- sigGen -----------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(SigGenWrapperCases))]
    public void SigGen_Wrapper_ProducesExactAcvpSignature(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigGen, tcId);

        var result = _provider.SignMlDsa65(c.PromptHex("message"), c.PromptHex("sk"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Should().Equal(c.ExpectedHex("signature"), $"tcId {tcId}");
    }

    /// <summary>
    /// Positive wrapper verification against a NIST known-answer signature. sigVer offers the wrapper
    /// only one empty-context case, and it is a reject, so the accept side is proved here: the sigGen
    /// signature, under the public key BouncyCastle derives from the vector's sk.
    /// </summary>
    [Theory]
    [MemberData(nameof(SigGenWrapperCases))]
    public void SigGen_Wrapper_VerifiesExactAcvpSignatureAndRejectsOneBitFlip(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigGen, tcId);
        var message = c.PromptHex("message");
        var signature = c.ExpectedHex("signature");
        var pk = MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, c.PromptHex("sk")).GetPublicKeyEncoded();

        _provider.VerifyMlDsa65(message, signature, pk).Should().Be(CryptoStatus.Success, $"tcId {tcId}");

        var flipped = (byte[])signature.Clone();
        flipped[0] ^= 0x01;
        _provider.VerifyMlDsa65(message, flipped, pk).Should().Be(CryptoStatus.InvalidSignature, $"tcId {tcId} one bit flipped");
    }

    [Theory]
    [MemberData(nameof(SigGenPrimitiveCases))]
    public void SigGen_BouncyCastleWithContext_ProducesExactAcvpSignature(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigGen, tcId);
        var message = c.PromptHex("message");

        // Same signer the wrapper constructs, plus the context the wrapper cannot pass.
        var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        signer.Init(true, WithContext(
            MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, c.PromptHex("sk")), c.PromptHex("context")));
        signer.BlockUpdate(message, 0, message.Length);

        signer.GenerateSignature().Should().Equal(c.ExpectedHex("signature"), $"tcId {tcId}");
    }

    // ---- sigVer -----------------------------------------------------------------------------

    [Theory]
    [MemberData(nameof(SigVerWrapperCases))]
    public void SigVer_Wrapper_ReturnsAcvpVerdict(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigVer, tcId);
        var expectedPass = c.Expected.GetProperty("testPassed").GetBoolean();

        var status = _provider.VerifyMlDsa65(c.PromptHex("message"), c.PromptHex("signature"), c.PromptHex("pk"));

        status.Should().Be(expectedPass ? CryptoStatus.Success : CryptoStatus.InvalidSignature, $"tcId {tcId}");
    }

    [Theory]
    [MemberData(nameof(SigVerPrimitiveCases))]
    public void SigVer_BouncyCastleWithContext_ReturnsAcvpVerdict(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigVer, tcId);
        var expectedPass = c.Expected.GetProperty("testPassed").GetBoolean();
        var message = c.PromptHex("message");

        var verifier = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
        verifier.Init(false, WithContext(
            MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, c.PromptHex("pk")), c.PromptHex("context")));
        verifier.BlockUpdate(message, 0, message.Length);

        verifier.VerifySignature(c.PromptHex("signature")).Should().Be(expectedPass, $"tcId {tcId}");
    }

    // ---- ContextSignatures (SEC-016 PR 8: the binding's signing context) --------------------
    // The wrapper CAN now pass a context, so the NIST context cases run through it too. Empty-context
    // cases are not a context signature (ContextSignatures refuses them), so they are skipped here.

    [Theory]
    [MemberData(nameof(SigGenPrimitiveCases))]
    public void SigGen_ContextSignatures_ProducesExactAcvpSignature(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigGen, tcId);
        var context = c.PromptHex("context");
        if (context.Length == 0) return;

        var result = Sorcha.Cryptography.Core.ContextSignatures.Sign(
            Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65, c.PromptHex("message"), c.PromptHex("sk"), context);

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Should().Equal(c.ExpectedHex("signature"), $"tcId {tcId}");
    }

    [Theory]
    [MemberData(nameof(SigVerPrimitiveCases))]
    public void SigVer_ContextSignatures_ReturnsAcvpVerdict(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlDsaSigVer, tcId);
        var context = c.PromptHex("context");
        if (context.Length == 0) return;

        Sorcha.Cryptography.Core.ContextSignatures.Verify(
                Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65, c.PromptHex("message"), c.PromptHex("signature"),
                c.PromptHex("pk"), context)
            .Should().Be(c.Expected.GetProperty("testPassed").GetBoolean(), $"tcId {tcId}");
    }

    private static ICipherParameters WithContext(ICipherParameters key, byte[] context) =>
        new ParametersWithContext(key, context);
}
