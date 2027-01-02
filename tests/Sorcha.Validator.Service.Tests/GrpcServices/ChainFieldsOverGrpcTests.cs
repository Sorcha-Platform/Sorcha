// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Google.Protobuf;
using Sorcha.Register.Models;
using Sorcha.Validator.Service.GrpcServices;
using Sorcha.Validator.Service.Services;
using Xunit;
using Transaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Validator.Service.Tests.GrpcServices;

/// <summary>
/// SEC-016 PR 11c: the proto <c>Transaction</c> carries the sequence number, previous transaction id and
/// recipients (appended fields 12–14), so a confirming validator's engine sees what the proposer's saw. Through
/// the real mapping AND the real wire bytes (<c>ToByteArray</c> → <c>ParseFrom</c>).
/// </summary>
public class ChainFieldsOverGrpcTests
{
    [Fact]
    public void SequencePreviousAndRecipients_SurviveTheWire()
    {
        var tx = Tx(sequence: 42, previous: "prev-tx", recipients: ["ws1a", "ws1b"]);

        var received = OverTheWire(tx);

        received.SequenceNumber.Should().Be(42UL);
        received.PreviousTransactionId.Should().Be("prev-tx");
        received.RecipientsWallets.Should().Equal("ws1a", "ws1b");
    }

    [Fact]
    public void AbsentFields_StayAbsent()
    {
        // An older proposer sends none of them: zero / empty on the wire must read back as absent, not as
        // an empty string or an empty list that a rule might treat as a value.
        var received = OverTheWire(Tx(sequence: 0, previous: null, recipients: null));

        received.SequenceNumber.Should().Be(0UL);
        received.PreviousTransactionId.Should().BeNull();
        received.RecipientsWallets.Should().BeNull();
    }

    private static Transaction OverTheWire(Transaction tx)
    {
        var bytes = ConsensusEngine.MapTransactionToProto(tx).ToByteArray();
        return ValidatorGrpcService.MapProtoToTransaction(Sorcha.Validator.Grpc.V1.Transaction.Parser.ParseFrom(bytes));
    }

    private static Transaction Tx(ulong sequence, string? previous, List<string>? recipients) => new()
    {
        TransactionId = "tx-1",
        RegisterId = "r",
        BlueprintId = "bp",
        ActionId = "1",
        Payload = JsonSerializer.Deserialize<JsonElement>("""{"a":1}"""),
        PayloadHash = "h",
        CreatedAt = DateTimeOffset.UtcNow,
        SequenceNumber = sequence,
        PreviousTransactionId = previous,
        RecipientsWallets = recipients,
        Signatures = [new RegisterSignature { PublicKey = [1], SignatureValue = [2], Algorithm = "ED25519", SignedAt = DateTimeOffset.UtcNow }],
    };
}
