// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 F6: a signer's algorithm name maps onto the ledger <see cref="SignatureAlgorithm"/> through
/// the registry, and never falls back to ED25519.
/// </summary>
public class SignatureAlgorithmNamesTests
{
    [Theory]
    [InlineData("ED25519", SignatureAlgorithm.ED25519)]
    [InlineData("ed25519", SignatureAlgorithm.ED25519)]
    [InlineData("NISTP256", SignatureAlgorithm.NISTP256)]
    [InlineData("P-256", SignatureAlgorithm.NISTP256)]
    [InlineData("ES256", SignatureAlgorithm.NISTP256)]
    [InlineData("RSA4096", SignatureAlgorithm.RSA4096)]
    [InlineData("ML-DSA-65", SignatureAlgorithm.ML_DSA_65)]
    [InlineData("ML_DSA_65", SignatureAlgorithm.ML_DSA_65)]
    [InlineData("SLH-DSA-128s", SignatureAlgorithm.SLH_DSA_128s)]
    [InlineData("SLH-DSA-192s", SignatureAlgorithm.SLH_DSA_192s)]
    [InlineData("SLH_DSA_192s", SignatureAlgorithm.SLH_DSA_192s)]
    public void ToSignatureEnum_KnownSigningAlgorithm_MapsToTheSameAlgorithm(string name, SignatureAlgorithm expected)
    {
        SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(name).Should().Be(expected);
    }

    [Fact]
    public void ToSignatureEnum_CanonicalHyphenatedName_IsNotMislabelledEd25519()
    {
        // The exact bug: Enum.TryParse("ML-DSA-65") fails, and the old code then chose ED25519.
        Enum.TryParse<SignatureAlgorithm>("ML-DSA-65", true, out _).Should().BeFalse(
            "this is why the old TryParse-or-ED25519 fallback mislabelled ML-DSA-65 signers");

        SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>("ML-DSA-65")
            .Should().NotBe(SignatureAlgorithm.ED25519);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    [InlineData("0")]
    [InlineData("ED-25519")]
    public void ToSignatureEnum_AbsentOrUnknown_Throws(string? name)
    {
        var act = () => SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(name);

        act.Should().Throw<UnknownAlgorithmException>();
    }

    [Fact]
    public void ToSignatureEnum_KeyEncapsulationAlgorithm_Throws()
    {
        var act = () => SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>("ML-KEM-768");

        act.Should().Throw<AlgorithmPurposeMismatchException>("a KEM cannot sign");
    }

    /// <summary>
    /// Canonical-bytes check. Roster entries are ledger payloads, serialised with
    /// <see cref="RegisterSerializationOptions.Canonical"/>. The resolver changes how the enum value
    /// is CHOSEN, not how it is WRITTEN, so an Ed25519 signer's entry must serialise byte-for-byte as
    /// it did when the value was the hard-coded <see cref="SignatureAlgorithm.ED25519"/>.
    /// </summary>
    [Fact]
    public void RosterEntry_Ed25519Signer_CanonicalBytesUnchanged()
    {
        var before = Entry(SignatureAlgorithm.ED25519);
        var after = Entry(SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>("ED25519"));

        var beforeJson = JsonSerializer.Serialize(before, RegisterSerializationOptions.Canonical);
        var afterJson = JsonSerializer.Serialize(after, RegisterSerializationOptions.Canonical);

        afterJson.Should().Be(beforeJson);
        afterJson.Should().Contain("\"algorithm\":\"ED25519\"");
    }

    [Fact]
    public void RosterEntry_MlDsa65Signer_IsWrittenAsTheEnumName()
    {
        var entry = Entry(SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>("ML-DSA-65"));

        JsonSerializer.Serialize(entry, RegisterSerializationOptions.Canonical)
            .Should().Contain("\"algorithm\":\"ML_DSA_65\"",
                "the ledger spelling stays the enum name; only the mislabel is gone");
    }

    private static ValidatorRosterEntry Entry(SignatureAlgorithm algorithm) => new()
    {
        ValidatorId = "ws11qvalidator",
        PublicKey = Convert.ToBase64String(new byte[32]),
        Algorithm = algorithm,
        DerivationContext = "sorcha:docket-signing",
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = new DateTimeOffset(2026, 12, 31, 0, 0, 0, TimeSpan.Zero),
    };
}
