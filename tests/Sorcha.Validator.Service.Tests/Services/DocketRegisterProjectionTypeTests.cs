// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Sorcha.Register.Models.Enums;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 8 review, finding G (#1777): the type the projection persists (and the Register indexes
/// on) must agree with the type the validator validated as. A label the validator does not treat as a
/// participant transaction must never be persisted as one.
/// </summary>
public class DocketRegisterProjectionTypeTests
{
    private static Transaction Labelled(string type) => new()
    {
        TransactionId = new string('a', 64),
        RegisterId = "r",
        Payload = JsonSerializer.Deserialize<JsonElement>("{}"),
        PayloadHash = new string('b', 64),
        CreatedAt = DateTimeOffset.UtcNow,
        Signatures = [],
        Metadata = new Dictionary<string, string> { ["Type"] = type }
    };

    [Theory]
    [InlineData("3")]
    [InlineData(" Participant")]
    [InlineData("Participant ")]
    [InlineData("Participant, Action")]
    [InlineData("Participant,Action")]
    public void ALabelThatIsNotExactlyAMemberName_IsNotPersistedAsParticipant(string label)
    {
        var tx = Labelled(label);

        TransactionTypeClassifier.IsParticipantTransaction(tx).Should().BeFalse("the validator does not treat it as one");
        DocketRegisterProjection.ResolveTransactionType(tx).Should().NotBe(TransactionType.Participant,
            "so it must not be persisted, and indexed, as one");
    }

    [Theory]
    [InlineData("Participant")]
    [InlineData("participant")]
    [InlineData("PARTICIPANT")]
    public void AnExactMemberName_IsPersistedAsTheValidatorClassifiedIt(string label)
    {
        var tx = Labelled(label);

        TransactionTypeClassifier.IsParticipantTransaction(tx).Should().BeTrue();
        DocketRegisterProjection.ResolveTransactionType(tx).Should().Be(TransactionType.Participant);
    }

    [Theory]
    [InlineData("Revocation", TransactionType.Revocation)]
    [InlineData("PresentationInitiated", TransactionType.PresentationInitiated)]
    [InlineData("Genesis", TransactionType.Control)]
    [InlineData("not-a-type", TransactionType.Action)]
    public void OtherMembers_StillRoundTripByName(string label, TransactionType expected)
    {
        DocketRegisterProjection.ResolveTransactionType(Labelled(label)).Should().Be(expected);
    }
}
