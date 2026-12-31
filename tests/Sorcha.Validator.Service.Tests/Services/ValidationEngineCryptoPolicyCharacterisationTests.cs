// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 characterisation of the <see cref="ValidationEngine"/> crypto-policy rule
/// (<c>ValidateCryptoPolicy</c>, <c>VAL_POLICY_001</c>), before and after PR 1b.
/// <para>
/// Drives the real engine. Every other rule is disabled and the payload hash matches, so the policy
/// rule is reached; the <c>BOGUS</c> row proves it is (a vacuous pass would show it as accepted).
/// T012 pinned the old private set (<c>AcceptedBefore</c>). PR 1b routes the rule through
/// <c>AlgorithmRegistry.TryResolveForSignature</c> (<c>AcceptedAfter</c>). This rule runs inside
/// <c>ConsensusEngine</c>'s docket vote, so every changed cell is consensus-visible.
/// </para>
/// </summary>
public class ValidationEngineCryptoPolicyCharacterisationTests
{
    private const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // Same probe rows as AlgorithmListCharacterisationTests (Sorcha.Cryptography.Tests), including
    // the two hazard rows the old Enum.TryParse-based converter accepted (mixed separators, comma lists).
    private static readonly (string Probe, bool AcceptedBefore, bool AcceptedAfter)[] Table =
    [
        ("ED25519",          true,  true),
        ("ed25519",          true,  true),
        ("NISTP256",         true,  true),
        ("NIST-P256",        true,  true),
        ("P-256",            false, true),   // registry alias (participant schema v1 spelling)
        ("P256",             true,  true),
        ("ECDSA-P256",       true,  true),
        ("ES256",            false, true),   // JOSE name; registry alias
        ("RSA4096",          true,  true),
        ("RSA-4096",         true,  true),
        ("RSA",              false, true),   // registry alias
        ("ML-DSA-65",        true,  true),
        ("MLDSA65",          true,  true),
        ("ML_DSA_65",        false, true),   // enum-name spelling (SignatureAlgorithm.ToString())
        ("SLH-DSA-128s",     true,  true),
        ("SLHDSA128S",       true,  true),
        ("SLH_DSA_128s",     false, true),   // enum-name spelling
        ("SLH-DSA-192s",     false, true),   // was missing from the set entirely
        ("SLHDSA192S",       false, true),
        ("SLH_DSA_192s",     false, true),
        ("ML-KEM-768",       false, false),  // key encapsulation only: cannot have signed
        ("MLKEM768",         false, false),
        ("ML_KEM_768",       false, false),
        ("0",                false, false),
        ("16",               false, false),
        (" ED25519 ",        false, false),
        ("BOGUS",            false, false),
        ("ML-DSA_65",        false, false),
        ("ED25519,NISTP256", false, false),
    ];

    public static TheoryData<string, bool> Rows()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (probe, _, after) in Table)
        {
            data.Add(probe, after);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task ValidationEngineCryptoPolicy_ResolvesThroughRegistry(string probe, bool accepted)
    {
        // SEC-016 PR 1b: was Characterisation_ValidationEngineRecognisedAlgorithms_PinsCurrentBehaviour,
        // which pinned the pre-registry private set (the AcceptedBefore column).
        var engine = CreateEngine();
        var tx = new Transaction
        {
            TransactionId = $"tx-{Guid.NewGuid():N}",
            RegisterId = "test-register",
            BlueprintId = "bp-1",
            ActionId = "1",
            Payload = JsonSerializer.Deserialize<JsonElement>("{}"),
            PayloadHash = EmptyPayloadHash,
            CreatedAt = DateTimeOffset.UtcNow,
            Signatures =
            [
                new RegisterSignature
                {
                    PublicKey = new byte[32],
                    SignatureValue = new byte[64],
                    Algorithm = probe,
                    SignedAt = DateTimeOffset.UtcNow
                }
            ]
        };

        var result = await engine.ValidateTransactionAsync(tx);

        // Never VAL_STRUCT/VAL_HASH: the policy rule must actually have run.
        result.Errors.Should().NotContain(e => e.Code.StartsWith("VAL_HASH", StringComparison.Ordinal));
        result.Errors.Any(e => e.Code == "VAL_POLICY_001").Should().Be(!accepted);
    }

    [Fact]
    public void NoSpellingAcceptedBefore_IsRefusedAfter()
    {
        // Replay safety: a docket the network voted for before PR 1b must still get the same vote
        // after it. AcceptedBefore is T012's executed pin of the old set, kept verbatim; this guards
        // the table against an edit that would quietly narrow acceptance.
        Table.Where(r => r.AcceptedBefore && !r.AcceptedAfter).Select(r => r.Probe)
            .Should().BeEmpty();
    }

    private static ValidationEngine CreateEngine()
    {
        var hashProvider = new Mock<IHashProvider>();
        hashProvider.Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(Convert.FromHexString(EmptyPayloadHash));

        var config = new ValidationEngineConfiguration
        {
            EnableSchemaValidation = false,
            EnableSignatureVerification = false,
            EnableChainValidation = false,
            EnableBlueprintConformance = false,
            EnableGovernanceValidation = false,
            EnableFileReferenceValidation = false,
            EnableRoutingValidation = false,
            EnableCryptoPolicyValidation = true,
            EnableParallelValidation = false,
            MaxClockSkew = TimeSpan.FromMinutes(5),
            MaxTransactionAge = TimeSpan.FromHours(1)
        };

        return new ValidationEngine(
            Options.Create(config),
            new Mock<IBlueprintCache>().Object,
            hashProvider.Object,
            new Mock<ICryptoModule>().Object,
            new Mock<IWalletUtilities>().Object,
            new Mock<IRegisterServiceClient>().Object,
            new Mock<IRightsEnforcementService>().Object,
            new Mock<ILogger<ValidationEngine>>().Object);
    }
}
