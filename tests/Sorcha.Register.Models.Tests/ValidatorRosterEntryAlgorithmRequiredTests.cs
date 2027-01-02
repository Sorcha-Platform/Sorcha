// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Sorcha.Register.Models;
using Xunit;

namespace Sorcha.Register.Models.Tests;

/// <summary>
/// SEC-016 design §4.4: <see cref="ValidatorRosterEntry.Algorithm"/> is required ON READ. Ed25519 is the
/// enum's zero, so an entry that omitted the field used to read as Ed25519 whatever key it declared.
/// </summary>
public class ValidatorRosterEntryAlgorithmRequiredTests
{
    private const string WithAlgorithm =
        """{"validatorId":"ws1-v","publicKey":"AAEC","algorithm":"ML-DSA-65","derivationContext":"sorcha:docket-signing","status":"Active","authorizedAt":"2027-01-01T00:00:00+00:00"}""";

    private const string WithoutAlgorithm =
        """{"validatorId":"ws1-v","publicKey":"AAEC","derivationContext":"sorcha:docket-signing","status":"Active","authorizedAt":"2027-01-01T00:00:00+00:00"}""";

    [Fact]
    public void EntryWithoutAlgorithm_IsRefusedOnRead()
    {
        var act = () => JsonSerializer.Deserialize<ValidatorRosterEntry>(WithoutAlgorithm);

        act.Should().Throw<JsonException>().WithMessage("*algorithm*");
    }

    [Fact]
    public void EntryWithAlgorithm_Reads()
    {
        JsonSerializer.Deserialize<ValidatorRosterEntry>(WithAlgorithm)!.Algorithm
            .Should().Be(SignatureAlgorithm.ML_DSA_65);
    }

    [Theory]
    [InlineData("0")]
    [InlineData("null")]
    [InlineData("\"\"")]
    public void NumericNullOrEmptyAlgorithm_IsStillRefused(string value)
    {
        var json = WithAlgorithm.Replace("\"ML-DSA-65\"", value);

        var act = () => JsonSerializer.Deserialize<ValidatorRosterEntry>(json);

        act.Should().Throw<JsonException>();
    }

    [Fact]
    public void Serialisation_IsUnchanged()
    {
        // Required-on-read must not move canonical bytes: the roster is inside signed control payloads.
        var entry = new ValidatorRosterEntry
        {
            ValidatorId = "ws1-v",
            PublicKey = "AAEC",
            Algorithm = SignatureAlgorithm.ED25519,
            DerivationContext = "sorcha:docket-signing",
            Status = ValidatorKeyStatus.Active,
            AuthorizedAt = DateTimeOffset.Parse("2027-01-01T00:00:00+00:00"),
        };

        JsonSerializer.Serialize(entry).Should().Be(
            """{"validatorId":"ws1-v","publicKey":"AAEC","algorithm":"ED25519","derivationContext":"sorcha:docket-signing","status":"Active","authorizedAt":"2027-01-01T00:00:00+00:00"}""");
    }

    [Fact]
    public void ControlRecordWhoseRosterOmitsAnAlgorithm_ReadsAsNoRoster()
    {
        // The two-shape reader swallows the JsonException and reports no control record, so a consumer sees
        // "no roster" and refuses (fail closed) rather than an Ed25519 entry.
        var payload = """{"registerId":"0123456789abcdef0123456789abcdef","name":"r","createdAt":"2027-01-01T00:00:00+00:00","attestations":[],"validators":{"validators":["""
            + WithoutAlgorithm + """],"requiredSignatures":1,"version":1}}""";

        RegisterControlPayloadReader.TryRead(payload).Should().BeNull();
    }
}
