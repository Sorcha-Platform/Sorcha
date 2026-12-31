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
/// SEC-016 T012 CHARACTERISATION TESTS. These pin current behaviour; SEC-016 PR 1b changes this.
/// <para>
/// Drives the real <see cref="ValidationEngine"/> crypto-policy rule (the recognised-algorithm set
/// inside <c>ValidateCryptoPolicy</c>) and pins, per probe, whether <c>VAL_POLICY_001</c> is raised.
/// Every other rule is disabled and the payload hash matches, so the policy rule is reached; the
/// <c>BOGUS</c> row proves it is (a vacuous pass would show it as accepted).
/// </para>
/// </summary>
public class ValidationEngineCryptoPolicyCharacterisationTests
{
    private const string EmptyPayloadHash = "e3b0c44298fc1c149afbf4c8996fb92427ae41e4649b934ca495991b7852b855";

    // Same probe rows as AlgorithmListCharacterisationTests (Sorcha.Cryptography.Tests).
    private static readonly (string Probe, bool AcceptedToday)[] Table =
    [
        ("ED25519",       true),
        ("ed25519",       true),
        ("NISTP256",      true),
        ("NIST-P256",     true),
        ("P-256",         false),
        ("P256",          true),
        ("ECDSA-P256",    true),
        ("ES256",         false),
        ("RSA4096",       true),
        ("RSA-4096",      true),
        ("RSA",           false),
        ("ML-DSA-65",     true),
        ("MLDSA65",       true),
        ("ML_DSA_65",     false),
        ("SLH-DSA-128s",  true),
        ("SLHDSA128S",    true),
        ("SLH_DSA_128s",  false),
        ("SLH-DSA-192s",  false),
        ("SLHDSA192S",    false),
        ("SLH_DSA_192s",  false),
        ("ML-KEM-768",    false),
        ("MLKEM768",      false),
        ("ML_KEM_768",    false),
        ("0",             false),
        ("16",            false),
        (" ED25519 ",     false),
        ("BOGUS",         false),
    ];

    public static TheoryData<string, bool> Rows()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (probe, accepted) in Table)
        {
            data.Add(probe, accepted);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public async Task Characterisation_ValidationEngineRecognisedAlgorithms_PinsCurrentBehaviour(
        string probe, bool acceptedToday)
    {
        // Pins current behaviour; SEC-016 PR 1b changes this.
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
        result.Errors.Any(e => e.Code == "VAL_POLICY_001").Should().Be(!acceptedToday);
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
