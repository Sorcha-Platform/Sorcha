// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Serialization;
using Sorcha.Validator.Core.Validators;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Transaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// The SEC-016 research F1 claim, end to end: an ML-DSA-65 transaction, sealed through the REAL
/// <see cref="DocketRegisterProjection"/> and carried over the JSON wire to the register, re-verifies
/// from the stored document alone — and without PR 10's <c>Signatures[]</c> it cannot (a ws2 address is
/// a hash of the key). The Mongo leg is pinned separately (<c>SignerIdentityBsonRoundTripTests</c>).
/// </summary>
public class SignerIdentityReverificationTests
{
    private readonly CryptoModule _crypto = new();

    [Theory]
    [InlineData(WalletNetworks.ML_DSA_65)]
    [InlineData(WalletNetworks.SLH_DSA_128s)]
    [InlineData(WalletNetworks.ED25519)]
    public async Task SealedTransaction_ReverifiesFromTheStoredDocumentAlone(WalletNetworks network)
    {
        var (docket, _) = await SealedDocketAsync(network);

        var stored = ThroughTheWire(DocketRegisterProjection.ToDocketModel(docket));
        var result = await new StoredSignatureVerifier(_crypto).VerifyTransactionAsync(stored.Transactions.Single());

        result.Verdict.Should().Be(StoredSignatureVerdict.Verified, result.Reason);
    }

    [Fact]
    public async Task WithoutSignerIdentity_APostQuantumTransactionCannotBeReverified()
    {
        // What every ML-DSA document looked like before PR 10: the legacy projection shape.
        var (docket, _) = await SealedDocketAsync(WalletNetworks.ML_DSA_65);
        var stored = ThroughTheWire(DocketRegisterProjection.ToDocketModel(docket)).Transactions.Single();
        stored.Signatures = null;

        var result = await new StoredSignatureVerifier(_crypto).VerifyTransactionAsync(stored);

        result.Verdict.Should().Be(StoredSignatureVerdict.Unverifiable);
    }

    [Fact]
    public async Task SealedDocket_ProposerSignatureReverifiesFromTheStoredHeader()
    {
        var (docket, _) = await SealedDocketAsync(WalletNetworks.ML_DSA_65);
        var model = ThroughTheWire(DocketRegisterProjection.ToDocketModel(docket));

        var header = new DocketHeader { Hash = model.DocketHash, ProposerSignature = model.ProposerSignature };
        (await new StoredSignatureVerifier(_crypto).VerifyProposerAsync(header)).Verdict
            .Should().Be(StoredSignatureVerdict.Verified);
    }

    public static TheoryData<string?, bool> SenderShapes() => new()
    {
        // SignedBy as the producers set it: none (purpose-key producers), the genesis-ingestion label
        // (its ceremony artefact is standard base64), and a wallet address.
        { null, false },
        { "genesis-ceremony", true },
        { "<address>", false },
    };

    [Theory]
    [MemberData(nameof(SenderShapes))]
    public async Task WhatTheEngineAccepts_TheDocketWriteGateNeverRefuses(string? signedBy, bool standardBase64Input)
    {
        // The Register's docket-write gate (PR 10d) must agree with the Validator's signature rule:
        // a mismatch would be a 422 on every docket and sealing would stop. Drive the REAL engine, the
        // REAL projection, the JSON wire and the REAL verifier on each sender shape.
        var (docket, address) = await SealedDocketAsync(WalletNetworks.ED25519);
        var sig = docket.Transactions[0].Signatures[0];
        var claimed = signedBy == "<address>" ? address : signedBy;
        var submitted = AsSubmitted(sig, claimed, standardBase64Input);
        var tx = docket.Transactions[0];
        var resubmitted = new Transaction
        {
            TransactionId = tx.TransactionId,
            RegisterId = tx.RegisterId,
            Payload = tx.Payload,
            PayloadHash = tx.PayloadHash,
            CreatedAt = tx.CreatedAt,
            Signatures = [submitted],
        };
        var sealedDocket = new Docket
        {
            DocketId = docket.DocketId, RegisterId = docket.RegisterId, DocketNumber = docket.DocketNumber,
            DocketHash = docket.DocketHash, CreatedAt = docket.CreatedAt, ProposerValidatorId = docket.ProposerValidatorId,
            MerkleRoot = docket.MerkleRoot, ProposerSignature = docket.ProposerSignature, Transactions = [resubmitted],
        };

        var engine = new ValidationEngine(
            Microsoft.Extensions.Options.Options.Create(new Sorcha.Validator.Service.Configuration.ValidationEngineConfiguration { EnableSignatureVerification = true }),
            new Moq.Mock<Sorcha.Validator.Service.Services.Interfaces.IBlueprintCache>().Object,
            new HashProvider(), _crypto, new WalletUtilities(),
            new Moq.Mock<Sorcha.ServiceClients.Register.IRegisterServiceClient>().Object,
            new Moq.Mock<Sorcha.Validator.Service.Services.Interfaces.IRightsEnforcementService>().Object,
            new Moq.Mock<Microsoft.Extensions.Logging.ILogger<ValidationEngine>>().Object);
        (await engine.VerifySignaturesAsync(resubmitted)).Errors.Should().BeEmpty("the precondition: the engine accepts it");

        var stored = ThroughTheWire(DocketRegisterProjection.ToDocketModel(sealedDocket)).Transactions.Single();
        var result = await new StoredSignatureVerifier(_crypto).VerifyTransactionAsync(stored);

        result.IsRefusal.Should().BeFalse($"SignedBy={claimed ?? "<none>"}: {result.Code} {result.Reason}");
    }

    /// <summary>The Validator endpoint's decode of a submitted SignatureInfo (base64url, then standard).</summary>
    private static RegisterSignature AsSubmitted(RegisterSignature sig, string? signedBy, bool standardBase64)
    {
        string Encode(byte[] b) => standardBase64 ? Convert.ToBase64String(b) : System.Buffers.Text.Base64Url.EncodeToString(b);
        byte[] Decode(string v)
        {
            try { return System.Buffers.Text.Base64Url.DecodeFromChars(v); }
            catch (FormatException) { return Convert.FromBase64String(v); }
        }

        return new RegisterSignature
        {
            PublicKey = Decode(Encode(sig.PublicKey)),
            SignatureValue = Decode(Encode(sig.SignatureValue)),
            Algorithm = sig.Algorithm,
            SignedAt = sig.SignedAt,
            SignedBy = signedBy,
        };
    }

    private static Sorcha.ServiceClients.Register.DocketModel ThroughTheWire(Sorcha.ServiceClients.Register.DocketModel model) =>
        JsonSerializer.Deserialize<Sorcha.ServiceClients.Register.DocketModel>(
            JsonSerializer.Serialize(model, SorchaJson.Options), SorchaJson.Options)!;

    private async Task<(Docket Docket, string Sender)> SealedDocketAsync(WalletNetworks network)
    {
        var sender = (await _crypto.GenerateKeySetAsync(network)).Value!;
        var address = new WalletUtilities().PublicKeyToWallet(sender.PublicKey.Key!, (byte)network)!;
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"note":"F1"}""");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()))).ToLowerInvariant();
        var txId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var signature = (await _crypto.SignAsync(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}")), (byte)network, sender.PrivateKey.Key!)).Value!;

        var proposer = (await _crypto.GenerateKeySetAsync(WalletNetworks.ML_DSA_65)).Value!;
        var docketHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var proposerSignature = (await _crypto.SignAsync(
            Convert.FromHexString(docketHash), (byte)WalletNetworks.ML_DSA_65, proposer.PrivateKey.Key!)).Value!;

        return (new Docket
        {
            DocketId = docketHash,
            RegisterId = "r",
            DocketNumber = 3,
            DocketHash = docketHash,
            CreatedAt = DateTimeOffset.UtcNow,
            ProposerValidatorId = "v",
            MerkleRoot = new string('f', 64),
            ProposerSignature = new RegisterSignature
            {
                PublicKey = proposer.PublicKey.Key!,
                SignatureValue = proposerSignature,
                Algorithm = "ML-DSA-65",
                SignedAt = DateTimeOffset.UtcNow,
            },
            Transactions =
            [
                new Transaction
                {
                    TransactionId = txId,
                    RegisterId = "r",
                    Payload = payload,
                    PayloadHash = payloadHash,
                    CreatedAt = DateTimeOffset.UtcNow,
                    Signatures =
                    [
                        new RegisterSignature
                        {
                            PublicKey = sender.PublicKey.Key!,
                            SignatureValue = signature,
                            Algorithm = AlgorithmMapper.ToAlgorithmName(network),
                            SignedAt = DateTimeOffset.UtcNow,
                            SignedBy = address,
                        }
                    ],
                }
            ],
        }, address);
    }
}
