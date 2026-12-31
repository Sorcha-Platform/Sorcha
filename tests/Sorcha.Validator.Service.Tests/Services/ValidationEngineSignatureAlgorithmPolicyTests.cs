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
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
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
/// SEC-016 PR 1b, end to end: the real <see cref="ValidationEngine"/> with the real
/// <see cref="CryptoModule"/> and <see cref="HashProvider"/>, signature verification AND the
/// crypto-policy rule both enabled.
/// <para>
/// Before PR 1b an SLH-DSA-192s transaction with a perfectly valid signature was refused by the
/// policy rule (<c>VAL_POLICY_001</c>): the policy set and the verifier disagreed. A signature labelled
/// with a key-encapsulation algorithm must still be refused by policy.
/// </para>
/// </summary>
public class ValidationEngineSignatureAlgorithmPolicyTests
{
    private readonly ICryptoModule _crypto = new CryptoModule();
    private readonly IHashProvider _hash = new HashProvider();

    [Fact]
    public async Task ValidateTransactionAsync_ValidlySignedSlhDsa192s_PassesPolicyAndVerification()
    {
        var tx = await SignedTransactionAsync(WalletNetworks.SLH_DSA_192s, "SLH-DSA-192s");

        var result = await CreateEngine().ValidateTransactionAsync(tx);

        result.Errors.Should().BeEmpty();
        result.IsValid.Should().BeTrue();
    }

    [Fact]
    public async Task ValidateTransactionAsync_TamperedSlhDsa192s_FailsOnSignatureNotPolicy()
    {
        // Proves the passing test above actually verified the signature rather than skipping it.
        var tx = await SignedTransactionAsync(WalletNetworks.SLH_DSA_192s, "SLH-DSA-192s");
        tx.Signatures[0].SignatureValue[0] ^= 0xFF;

        var result = await CreateEngine().ValidateTransactionAsync(tx);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Code == "VAL_SIG_002");
        result.Errors.Should().NotContain(e => e.Code == "VAL_POLICY_001");
    }

    [Theory]
    [InlineData("ML-KEM-768")]
    [InlineData("MLKEM768")]
    [InlineData("ML_KEM_768")]
    public async Task ValidateTransactionAsync_SignatureLabelledWithKemAlgorithm_IsRefusedByPolicy(string label)
    {
        // A genuine ED25519 signature, relabelled: only the label is wrong, so only policy can refuse it.
        var tx = await SignedTransactionAsync(WalletNetworks.ED25519, label);

        var result = await CreateEngine().ValidateTransactionAsync(tx);

        result.IsValid.Should().BeFalse();
        var policy = result.Errors.Should().ContainSingle(e => e.Code == "VAL_POLICY_001").Subject;
        policy.Message.Should().Contain("is not a signature algorithm");
    }

    [Fact]
    public async Task ValidateTransactionAsync_UnderscoreLabel_PassesPolicyButFailsVerification()
    {
        // Pins a known gap rather than endorsing it: the policy rule now accepts the enum-name spelling
        // ML_DSA_65 (a registry alias), but VerifySignaturesAsync still maps the label through
        // AlgorithmMapper, which has no underscore spellings. The transaction is refused (fail closed)
        // on VAL_SIG_001, so the policy widening for underscore labels is not a net consensus widening.
        var tx = await SignedTransactionAsync(WalletNetworks.ML_DSA_65, "ML_DSA_65");

        var result = await CreateEngine().ValidateTransactionAsync(tx);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().Contain(e => e.Code == "VAL_SIG_001");
        result.Errors.Should().NotContain(e => e.Code == "VAL_POLICY_001");
    }

    private async Task<Transaction> SignedTransactionAsync(WalletNetworks network, string label)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"note":"sec-016 pr 1b"}""");
        var payloadHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload)))).ToLowerInvariant();
        var txId = $"tx-{Guid.NewGuid():N}";

        // The engine verifies SHA-256("{TransactionId}:{PayloadHash}").
        var signedHash = SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));

        var keySet = await _crypto.GenerateKeySetAsync(network);
        keySet.IsSuccess.Should().BeTrue(keySet.ErrorMessage);
        var signature = await _crypto.SignAsync(signedHash, (byte)network, keySet.Value!.PrivateKey.Key!);
        signature.IsSuccess.Should().BeTrue(signature.ErrorMessage);

        return new Transaction
        {
            TransactionId = txId,
            RegisterId = "test-register",
            BlueprintId = "bp-1",
            ActionId = "1",
            Payload = payload,
            PayloadHash = payloadHash,
            CreatedAt = DateTimeOffset.UtcNow,
            Signatures =
            [
                new RegisterSignature
                {
                    PublicKey = keySet.Value.PublicKey.Key!,
                    SignatureValue = signature.Value!,
                    Algorithm = label,
                    SignedAt = DateTimeOffset.UtcNow
                }
            ]
        };
    }

    private ValidationEngine CreateEngine()
    {
        var config = new ValidationEngineConfiguration
        {
            EnableSchemaValidation = false,
            EnableSignatureVerification = true,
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
            _hash,
            _crypto,
            new WalletUtilities(),
            new Mock<IRegisterServiceClient>().Object,
            new Mock<IRightsEnforcementService>().Object,
            new Mock<ILogger<ValidationEngine>>().Object);
    }
}
