// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Text.Json;
using FluentAssertions;
using Sorcha.Register.Models;
using Sorcha.Serialization;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Transaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 10 (research F1): the projection persists WHO signed — every signer's algorithm and
/// public key on the transaction, and the proposer's on the docket — so a transaction is
/// re-verifiable from the register's own data. Drives the real <see cref="DocketRegisterProjection"/>.
/// </summary>
public class DocketRegisterProjectionSignerIdentityTests
{
    private static readonly DateTimeOffset At = new(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

    [Fact]
    public void Transaction_PersistsEverySignerWithAlgorithmAndKey_FirstMatchingTheLegacySignature()
    {
        var docket = Docket(
            Sig("ML-DSA-65", key: [1, 2, 3], sig: [4, 5, 6], signedBy: "ws21sender"),
            Sig("ED25519", key: [7, 8], sig: [9, 10]));

        var tx = DocketRegisterProjection.ToDocketModel(docket).Transactions.Single();

        tx.Signatures.Should().HaveCount(2);
        tx.Signatures![0].Algorithm.Should().Be("ML-DSA-65");
        tx.Signatures[0].PublicKey.Should().Be(Base64Url.EncodeToString([1, 2, 3]));
        tx.Signatures[0].Signature.Should().Be(tx.Signature,
            "entry 0 is the sender's signature, the same bytes as the legacy field");
        tx.Signatures[1].Algorithm.Should().Be("ED25519");
        tx.Signatures[1].PublicKey.Should().Be(Base64Url.EncodeToString([7, 8]));
    }

    [Theory]
    [InlineData("NIST-P256", "NISTP256")]
    [InlineData("P-256", "NISTP256")]
    [InlineData("ed25519", "ED25519")]
    [InlineData("ML-DSA-65", "ML-DSA-65")]
    public void Transaction_RecordsTheCanonicalAlgorithmName(string submitted, string persisted)
    {
        var tx = DocketRegisterProjection.ToDocketModel(Docket(Sig(submitted, [1], [2])))
            .Transactions.Single();

        tx.Signatures!.Single().Algorithm.Should().Be(persisted);
    }

    [Fact]
    public void Transaction_UnresolvableAlgorithm_IsRecordedAsGiven_NeverReplacedByAGuess()
    {
        // Refusing an unknown algorithm is the validator's job; the projection must not invent one
        // (the old `?? "ED25519"` did exactly that). A verifier resolves fail-closed, so this can
        // never verify.
        var tx = DocketRegisterProjection.ToDocketModel(Docket(Sig("NOT-AN-ALGORITHM", [1], [2])))
            .Transactions.Single();

        tx.Signatures!.Single().Algorithm.Should().Be("NOT-AN-ALGORITHM");
    }

    [Fact]
    public void Transaction_WithNoSignatures_PersistsNoSignaturesElement()
    {
        var tx = DocketRegisterProjection.ToDocketModel(Docket()).Transactions.Single();

        tx.Signatures.Should().BeNull();
        JsonSerializer.Serialize(tx, RegisterSerializationOptions.Canonical)
            .Should().NotContain("\"signatures\"");
    }

    [Fact]
    public void Docket_PersistsTheProposerSignature()
    {
        var model = DocketRegisterProjection.ToDocketModel(Docket(Sig("ED25519", [1], [2])));

        model.ProposerSignature.Should().NotBeNull();
        model.ProposerSignature!.Algorithm.Should().Be("ML-DSA-65");
        model.ProposerSignature.PublicKey.Should().Be(Base64Url.EncodeToString([9, 9]));
        model.ProposerSignature.Signature.Should().Be(Base64Url.EncodeToString([8, 8]));
    }

    [Fact]
    public void SignerIdentity_SurvivesTheJsonWireToTheRegister()
    {
        // Validator -> Register is JSON (SorchaJson options); the Register serves canonical options
        // to peers. Both must carry the new fields through.
        var model = DocketRegisterProjection.ToDocketModel(Docket(Sig("ML-DSA-65", [1, 2], [3, 4], "ws21s")));

        foreach (var options in new[] { SorchaJson.Options, RegisterSerializationOptions.Canonical })
        {
            var tx = JsonSerializer.Deserialize<TransactionModel>(
                JsonSerializer.Serialize(model.Transactions[0], options), options)!;
            tx.Signatures.Should().ContainSingle();
            tx.Signatures![0].Algorithm.Should().Be("ML-DSA-65");
            tx.Signatures[0].PublicKey.Should().Be(Base64Url.EncodeToString([1, 2]));
            tx.Signatures[0].Signature.Should().Be(Base64Url.EncodeToString([3, 4]));

            var header = JsonSerializer.Deserialize<DocketHeader>(JsonSerializer.Serialize(new DocketHeader
            {
                Hash = model.DocketHash,
                ProposerSignature = model.ProposerSignature,
            }, options), options)!;
            header.ProposerSignature!.Signature.Should().Be(model.ProposerSignature!.Signature);
        }
    }

    private static RegisterSignature Sig(string algorithm, byte[] key, byte[] sig, string? signedBy = null) => new()
    {
        Algorithm = algorithm,
        PublicKey = key,
        SignatureValue = sig,
        SignedAt = At,
        SignedBy = signedBy,
    };

    private static Docket Docket(params RegisterSignature[] signatures) => new()
    {
        DocketId = "d",
        RegisterId = "r",
        DocketNumber = 1,
        DocketHash = new string('e', 64),
        CreatedAt = At,
        ProposerValidatorId = "v",
        MerkleRoot = new string('f', 64),
        ProposerSignature = new RegisterSignature
        {
            Algorithm = "ML-DSA-65",
            PublicKey = [9, 9],
            SignatureValue = [8, 8],
            SignedAt = At,
        },
        Transactions =
        [
            new Transaction
            {
                TransactionId = new string('a', 64),
                RegisterId = "r",
                Payload = JsonSerializer.Deserialize<JsonElement>("{}"),
                PayloadHash = new string('c', 64),
                CreatedAt = At,
                Signatures = [.. signatures],
            }
        ],
    };
}
