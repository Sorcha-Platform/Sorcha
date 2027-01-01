// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.Register.Service.Tests.Helpers;
using Sorcha.Serialization;
using Xunit;

namespace Sorcha.Register.Service.Tests.Endpoints;

/// <summary>
/// SEC-016 PR 10a/10d: the REAL docket-write endpoint persists signer identity — the proposer signature on
/// the docket and each transaction's <c>Signatures[]</c> — and serves them back. Without every hop
/// (client WriteDocketRequest, server WriteDocketRequest, <c>new DocketHeader</c>) the field is dropped
/// silently on the wire.
/// </summary>
[Collection("RegisterWebApp")]
public class DocketWriteSignerIdentityTests : IClassFixture<RegisterServiceWebApplicationFactory>
{
    private readonly HttpClient _client;

    public DocketWriteSignerIdentityTests(RegisterServiceWebApplicationFactory factory)
    {
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task WriteDocket_PersistsProposerSignatureAndTransactionSignatures()
    {
        var registerId = "signerid" + Guid.NewGuid().ToString("N")[..24];
        var (tx, proposer, docketHash) = await SignedAsync(registerId);

        var write = await PostDocketAsync(registerId, tx, proposer, docketHash);
        write.IsSuccessStatusCode.Should().BeTrue(await write.Content.ReadAsStringAsync());

        var docket = await _client.GetFromJsonAsync<DocketHeader>(
            $"/api/registers/{registerId}/dockets/0", SorchaJson.Options);
        docket!.ProposerSignature.Should().BeEquivalentTo(proposer);

        var stored = await _client.GetFromJsonAsync<TransactionModel>(
            $"/api/registers/{registerId}/transactions/{tx.TxId}", SorchaJson.Options);
        stored!.Signatures.Should().ContainSingle().Which.Should().BeEquivalentTo(tx.Signatures![0]);
    }

    [Fact]
    public async Task WriteDocket_TransactionWhoseSignaturesDisagreeWithSignature_IsRefused_AndNothingIsWritten()
    {
        // SEC-016 PR 10d: the agreement rule bites where a TransactionModel arrives from outside.
        var registerId = "signerbad" + Guid.NewGuid().ToString("N")[..24];
        var (tx, proposer, docketHash) = await SignedAsync(registerId);
        tx.Signature = System.Buffers.Text.Base64Url.EncodeToString(new byte[64]);

        var write = await PostDocketAsync(registerId, tx, proposer, docketHash);

        write.StatusCode.Should().Be(HttpStatusCode.UnprocessableEntity);
        (await write.Content.ReadAsStringAsync()).Should().Contain("VAL_SIG_005");
        (await _client.GetAsync($"/api/registers/{registerId}/dockets/0")).IsSuccessStatusCode
            .Should().BeFalse("the refusal comes before the register is created or anything is written");
    }

    [Fact]
    public async Task WriteDocket_ProposerSignatureThatDoesNotVerify_IsRecordedNotRefused()
    {
        // Review: the Validator does not verify its own proposer signature before writing, so the gate
        // must not either — a 422 after the lease is confirmed loses the batch.
        var registerId = "signerprop" + Guid.NewGuid().ToString("N")[..24];
        var (tx, proposer, _) = await SignedAsync(registerId);

        var write = await PostDocketAsync(registerId, tx, proposer, docketHash: new string('9', 64));

        write.IsSuccessStatusCode.Should().BeTrue(await write.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ReplicatedWrite_ThatDoesNotReverify_IsAcceptedNotRefused()
    {
        // Review: a replica refusing a historical docket stalls replication at that height forever.
        var registerId = "signerrepl" + Guid.NewGuid().ToString("N")[..24];
        var (tx, proposer, docketHash) = await SignedAsync(registerId);
        tx.Signature = System.Buffers.Text.Base64Url.EncodeToString(new byte[64]);

        var write = await PostDocketAsync(registerId, tx, proposer, docketHash, replicated: true);

        write.IsSuccessStatusCode.Should().BeTrue(await write.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task ResentDocketAlreadyStored_GetsTheIdempotencyAnswer_Not422()
    {
        // A docket stored before the gate tightened (or a retry) must reach the reconciliation: a
        // matching re-send is a success, never a 422.
        var registerId = "signerresend" + Guid.NewGuid().ToString("N")[..24];
        var (tx, proposer, docketHash) = await SignedAsync(registerId);
        (await PostDocketAsync(registerId, tx, proposer, docketHash, replicated: true)).IsSuccessStatusCode.Should().BeTrue();
        tx.Signature = System.Buffers.Text.Base64Url.EncodeToString(new byte[64]);

        var resend = await PostDocketAsync(registerId, tx, proposer, docketHash);

        resend.StatusCode.Should().NotBe(HttpStatusCode.UnprocessableEntity);
    }

    [Fact]
    public async Task SubmitTransaction_WithSignerIdentityThatDoesNotVerify_IsRefused()
    {
        var registerId = "signersub" + Guid.NewGuid().ToString("N")[..24];
        var (tx, _, _) = await SignedAsync(registerId);
        tx.Signatures![0].Signature = tx.Signature = System.Buffers.Text.Base64Url.EncodeToString(new byte[64]);

        var response = await _client.PostAsJsonAsync($"/api/registers/{registerId}/transactions", tx, SorchaJson.Options);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("VAL_SIG_002");
    }

    private Task<HttpResponseMessage> PostDocketAsync(
        string registerId, TransactionModel tx, LedgerSignature proposer, string docketHash, bool replicated = false) =>
        _client.PostAsJsonAsync($"/api/registers/{registerId}/dockets", new
        {
            DocketId = docketHash,
            DocketNumber = 0L,
            PreviousHash = (string?)null,
            DocketHash = docketHash,
            CreatedAt = DateTimeOffset.UtcNow,
            TransactionIds = new[] { tx.TxId },
            ProposerValidatorId = "validator-1",
            MerkleRoot = new string('c', 64),
            Transactions = new[] { tx },
            ProposerSignature = proposer,
            ReplicatedFromPeer = replicated,
        }, SorchaJson.Options);

    /// <summary>A genesis-shaped transaction and docket, really signed (ML-DSA-65 sender, Ed25519 proposer).</summary>
    private static async Task<(TransactionModel Tx, LedgerSignature Proposer, string DocketHash)> SignedAsync(string registerId)
    {
        var crypto = new Sorcha.Cryptography.Core.CryptoModule();
        var sender = (await crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65)).Value!;
        var txId = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var payloadHash = new string('d', 64);
        var digest = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));
        var txSignature = System.Buffers.Text.Base64Url.EncodeToString(
            (await crypto.SignAsync(digest, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65, sender.PrivateKey.Key!)).Value!);
        var tx = new TransactionModel
        {
            TxId = txId,
            PrevTxId = string.Empty,
            RegisterId = registerId,
            SenderWallet = new Sorcha.Cryptography.Utilities.WalletUtilities().PublicKeyToWallet(
                sender.PublicKey.Key!, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ML_DSA_65)!,
            TimeStamp = DateTime.UtcNow,
            Signature = txSignature,
            Signatures =
            [
                new LedgerSignature
                {
                    Algorithm = "ML-DSA-65",
                    PublicKey = System.Buffers.Text.Base64Url.EncodeToString(sender.PublicKey.Key!),
                    Signature = txSignature,
                }
            ],
            Payloads = [new PayloadModel { Hash = payloadHash, Data = "e30", ContentEncoding = "base64url" }],
            MetaData = new TransactionMetaData { RegisterId = registerId, TransactionType = TransactionType.Control },
        };

        var proposerKeys = (await crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ED25519)).Value!;
        var docketHash = Convert.ToHexString(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var proposerSignature = (await crypto.SignAsync(
            Convert.FromHexString(docketHash), (byte)Sorcha.Cryptography.Enums.WalletNetworks.ED25519, proposerKeys.PrivateKey.Key!)).Value!;
        var proposer = new LedgerSignature
        {
            Algorithm = "ED25519",
            PublicKey = System.Buffers.Text.Base64Url.EncodeToString(proposerKeys.PublicKey.Key!),
            Signature = System.Buffers.Text.Base64Url.EncodeToString(proposerSignature),
        };
        return (tx, proposer, docketHash);
    }

    [Fact]
    public async Task WriteDocket_FromAnOlderValidator_StoresNoSignerIdentity()
    {
        var registerId = "signerold" + Guid.NewGuid().ToString("N")[..24];
        var tx = new TransactionModel
        {
            TxId = new string('d', 64),
            RegisterId = registerId,
            SenderWallet = "ws11example",
            TimeStamp = DateTime.UtcNow,
            Signature = "AQID",
            Payloads = [],
            MetaData = new TransactionMetaData { RegisterId = registerId, TransactionType = TransactionType.Control },
        };

        var write = await _client.PostAsJsonAsync($"/api/registers/{registerId}/dockets", new
        {
            DocketId = new string('e', 64),
            DocketNumber = 0L,
            DocketHash = new string('e', 64),
            CreatedAt = DateTimeOffset.UtcNow,
            TransactionIds = new[] { tx.TxId },
            ProposerValidatorId = "validator-1",
            MerkleRoot = new string('f', 64),
            Transactions = new[] { tx },
        }, SorchaJson.Options);
        write.IsSuccessStatusCode.Should().BeTrue(await write.Content.ReadAsStringAsync());

        var raw = await _client.GetStringAsync($"/api/registers/{registerId}/dockets/0");
        raw.Should().NotContainEquivalentOf("proposerSignature");
        var rawTx = await _client.GetStringAsync($"/api/registers/{registerId}/transactions/{tx.TxId}");
        rawTx.Should().NotContainEquivalentOf("\"signatures\"");
    }
}
