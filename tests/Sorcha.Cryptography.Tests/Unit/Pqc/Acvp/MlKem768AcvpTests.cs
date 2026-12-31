// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Org.BouncyCastle.Crypto.Kems;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Prng;
using Org.BouncyCastle.Security;
using Sorcha.Cryptography.Core;
using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc.Acvp;

/// <summary>
/// ML-KEM-768 (FIPS 203) against NIST ACVP vectors (SEC-016 T019). Which cases run, and at which
/// layer, is decided by <see cref="AcvpClassifier"/>. Provenance: <c>TestVectors/Nist/README.md</c>.
/// </summary>
public sealed class MlKem768AcvpTests : IDisposable
{
    private readonly PqcEncapsulationProvider _provider = new();

    public void Dispose() => _provider.Dispose();

    public static TheoryData<int> KeyGenCases => AcvpClassifier.TcIds(AcvpVectorSet.MlKemKeyGen, AcvpLayer.Primitive);
    public static TheoryData<int> EncapCases => AcvpClassifier.TcIds(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Primitive, "encapsulation");
    public static TheoryData<int> DecapCases => AcvpClassifier.TcIds(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Wrapper, "decapsulation");
    public static TheoryData<int> DkCheckCases => AcvpClassifier.TcIds(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Wrapper, "decapsulationKeyCheck");
    public static TheoryData<int> EkCheckCases => AcvpClassifier.TcIds(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Wrapper, "encapsulationKeyCheck");

    [Theory]
    [MemberData(nameof(KeyGenCases))]
    public void KeyGen_FromSeed_MatchesAcvpEncapsulationAndDecapsulationKey(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlKemKeyGen, tcId);
        c.GroupString("parameterSet").Should().Be("ML-KEM-768");

        // FIPS 203 ML-KEM.KeyGen_internal(d, z): the 64-byte seed is d || z (the JSON lists z first).
        var seed = c.PromptHex("d").Concat(c.PromptHex("z")).ToArray();
        var dk = MLKemPrivateKeyParameters.FromSeed(MLKemParameters.ml_kem_768, seed);

        dk.GetPublicKeyEncoded().Should().Equal(c.ExpectedHex("ek"), $"tcId {tcId} ek");
        dk.GetEncoded().Should().Equal(c.ExpectedHex("dk"), $"tcId {tcId} dk");

        // ...and the wrapper agrees on the ek it derives from that dk.
        var ek = _provider.CalculateMlKem768PublicKey(dk.GetEncoded());
        ek.IsSuccess.Should().BeTrue(ek.ErrorMessage);
        ek.Value.Should().Equal(c.ExpectedHex("ek"), $"tcId {tcId} wrapper ek");
    }

    [Theory]
    [MemberData(nameof(EncapCases))]
    public void Encapsulate_BouncyCastleWithInjectedM_MatchesAcvpCiphertextAndKey(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlKemEncapDecap, tcId);
        c.GroupString("parameterSet").Should().Be("ML-KEM-768");

        var ek = MLKemPublicKeyParameters.FromEncoding(MLKemParameters.ml_kem_768, c.PromptHex("ek"));
        var random = new SecureRandom(new ExactBytesGenerator(c.PromptHex("m")));
        var encapsulator = new MLKemEncapsulator(MLKemParameters.ml_kem_768);
        encapsulator.Init(new ParametersWithRandom(ek, random));

        var ciphertext = new byte[encapsulator.EncapsulationLength];
        var secret = new byte[encapsulator.SecretLength];
        encapsulator.Encapsulate(ciphertext, 0, ciphertext.Length, secret, 0, secret.Length);

        ciphertext.Should().Equal(c.ExpectedHex("c"), $"tcId {tcId} c");
        secret.Should().Equal(c.ExpectedHex("k"), $"tcId {tcId} k");
    }

    [Theory]
    [MemberData(nameof(DecapCases))]
    public void Decapsulate_Wrapper_MatchesAcvpKeyIncludingImplicitRejection(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlKemEncapDecap, tcId);
        c.GroupString("parameterSet").Should().Be("ML-KEM-768");

        // For a modified ciphertext FIPS 203 requires implicit rejection: decapsulation "succeeds"
        // and returns K-bar = J(z || c), which is the k the vector expects.
        var result = _provider.Decapsulate(c.PromptHex("c"), c.PromptHex("dk"));

        result.IsSuccess.Should().BeTrue(result.ErrorMessage);
        result.Value.Should().Equal(c.ExpectedHex("k"), $"tcId {tcId}");
    }

    [Theory]
    [MemberData(nameof(DkCheckCases))]
    public void DecapsulationKeyCheck_Wrapper_RefusesExactlyTheKeysAcvpRejects(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlKemEncapDecap, tcId);
        c.GroupString("parameterSet").Should().Be("ML-KEM-768");
        var expectedValid = c.Expected.GetProperty("testPassed").GetBoolean();

        // Any well-formed-length ciphertext: the FIPS 203 section 7.3 dk check comes first.
        var result = _provider.Decapsulate(new byte[PqcEncapsulationProvider.CiphertextSize], c.PromptHex("dk"));

        result.IsSuccess.Should().Be(expectedValid, $"tcId {tcId}: ACVP testPassed={expectedValid}");
    }

    [Theory]
    [MemberData(nameof(EkCheckCases))]
    public void EncapsulationKeyCheck_Wrapper_RefusesExactlyTheKeysAcvpRejects(int tcId)
    {
        var c = AcvpVectorSet.Get(AcvpVectorSet.MlKemEncapDecap, tcId);
        c.GroupString("parameterSet").Should().Be("ML-KEM-768");
        var expectedValid = c.Expected.GetProperty("testPassed").GetBoolean();

        var result = _provider.Encapsulate(c.PromptHex("ek"));
        result.Value?.Dispose();

        result.IsSuccess.Should().Be(expectedValid, $"tcId {tcId}: ACVP testPassed={expectedValid}");
    }

    /// <summary>
    /// Hands out exactly the supplied bytes, then throws: if BouncyCastle asked for more (or other)
    /// randomness than the 32-byte m, the test fails loudly instead of silently mixing in fresh entropy.
    /// </summary>
    private sealed class ExactBytesGenerator(byte[] bytes) : IRandomGenerator
    {
        private int _offset;

        public void AddSeedMaterial(byte[] seed) { }
        public void AddSeedMaterial(ReadOnlySpan<byte> seed) { }
        public void AddSeedMaterial(long seed) { }
        public void NextBytes(byte[] bytes) => NextBytes(bytes.AsSpan());
        public void NextBytes(byte[] bytes, int start, int len) => NextBytes(bytes.AsSpan(start, len));

        public void NextBytes(Span<byte> output)
        {
            if (_offset + output.Length > bytes.Length)
                throw new InvalidOperationException(
                    $"requested {output.Length} random bytes with {bytes.Length - _offset} of the injected m left");
            bytes.AsSpan(_offset, output.Length).CopyTo(output);
            _offset += output.Length;
        }
    }
}
