// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11d (review F2), <c>VAL_STRUCT_012</c>: a payload that carries a register roster must be a Control
/// transaction. The Peer reads rosters from bound content (the type label is outside the Merkle leaf); the Validator's
/// roster service reads Control-typed transactions. They agree only if a roster is never sealed under another type.
/// Real <see cref="ValidationEngine"/>.
/// </summary>
public class ValidationEngineRosterShapeTests
{
    private static readonly JsonSerializerOptions Relaxed = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private static string RosterPayload() => JsonSerializer.Serialize(new ControlTransactionPayload
    {
        Version = 1,
        Roster = new RegisterControlRecord
        {
            RegisterId = "0123456789abcdef0123456789abcdef",
            Name = "r",
            CreatedAt = DateTimeOffset.UtcNow,
            Validators = new ValidatorRoster
            {
                Validators =
                [
                    new ValidatorRosterEntry
                    {
                        ValidatorId = "ws1-x", PublicKey = Convert.ToBase64String(new byte[32]),
                        Algorithm = SignatureAlgorithm.ED25519, DerivationContext = "sorcha:docket-signing",
                        Status = ValidatorKeyStatus.Active, AuthorizedAt = DateTimeOffset.UtcNow,
                    }
                ],
            },
        },
    }, RegisterSerializationOptions.Canonical);

    [Theory]
    [InlineData(null)]
    [InlineData("Action")]
    [InlineData("Participant")]
    public async Task ARosterBearingPayloadUnderAnotherType_IsRefused(string? type)
    {
        var result = await Engine().ValidateTransactionAsync(Tx(RosterPayload(), type));

        result.Errors.Should().Contain(e => e.Code == "VAL_STRUCT_012");
    }

    [Theory]
    [InlineData("Control")]
    [InlineData("Genesis")]
    public async Task ARosterBearingControlTransaction_IsNotRefusedByThisRule(string type)
    {
        var result = await Engine().ValidateTransactionAsync(Tx(RosterPayload(), type));

        result.Errors.Should().NotContain(e => e.Code == "VAL_STRUCT_012");
    }

    [Fact]
    public async Task AnOrdinaryPayload_IsNotRefusedByThisRule()
    {
        var result = await Engine().ValidateTransactionAsync(Tx("""{"note":"hello","roster":null}""", "Action"));

        result.Errors.Should().NotContain(e => e.Code == "VAL_STRUCT_012");
    }

    private static Transaction Tx(string payloadJson, string? type)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>(payloadJson);
        var metadata = new Dictionary<string, string>();
        if (type is not null)
            metadata["Type"] = type;
        return new Transaction
        {
            TransactionId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            RegisterId = "test-register",
            BlueprintId = "bp-1",
            ActionId = "1",
            Payload = payload,
            PayloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, Relaxed)))),
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = metadata,
            Signatures =
            [
                new RegisterSignature { PublicKey = [1], SignatureValue = [2], Algorithm = "ED25519", SignedAt = DateTimeOffset.UtcNow }
            ],
        };
    }

    private static ValidationEngine Engine() => new(
        Options.Create(new ValidationEngineConfiguration
        {
            EnableSchemaValidation = false, EnableSignatureVerification = false, EnableChainValidation = false,
            EnableBlueprintConformance = false, EnableGovernanceValidation = false, EnableFileReferenceValidation = false,
            EnableRoutingValidation = false, EnableCryptoPolicyValidation = false,
            MaxClockSkew = TimeSpan.FromMinutes(5), MaxTransactionAge = TimeSpan.FromHours(1),
        }),
        new Mock<IBlueprintCache>().Object, new HashProvider(), new CryptoModule(), new WalletUtilities(),
        new Mock<IRegisterServiceClient>().Object, new Mock<IRightsEnforcementService>().Object,
        new Mock<ILogger<ValidationEngine>>().Object);
}
