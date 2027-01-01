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
/// SEC-016 PR 10: the REAL docket-write endpoint persists signer identity — the proposer signature on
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
        var proposer = new LedgerSignature { Algorithm = "ML-DSA-65", PublicKey = "AQID", Signature = "BAUG" };
        var signer = new LedgerSignature { Algorithm = "ML-DSA-65", PublicKey = "BwgJ", Signature = "CgsM" };
        var tx = new TransactionModel
        {
            TxId = new string('a', 64),
            PrevTxId = string.Empty,
            RegisterId = registerId,
            SenderWallet = "ws21example",
            TimeStamp = DateTime.UtcNow,
            Signature = signer.Signature,
            Signatures = [signer],
            Payloads = [],
            MetaData = new TransactionMetaData { RegisterId = registerId, TransactionType = TransactionType.Control },
        };

        var write = await _client.PostAsJsonAsync($"/api/registers/{registerId}/dockets", new
        {
            DocketId = new string('b', 64),
            DocketNumber = 0L,
            PreviousHash = (string?)null,
            DocketHash = new string('b', 64),
            CreatedAt = DateTimeOffset.UtcNow,
            TransactionIds = new[] { tx.TxId },
            ProposerValidatorId = "validator-1",
            MerkleRoot = new string('c', 64),
            Transactions = new[] { tx },
            ProposerSignature = proposer,
        }, SorchaJson.Options);
        write.IsSuccessStatusCode.Should().BeTrue(await write.Content.ReadAsStringAsync());

        var docket = await _client.GetFromJsonAsync<DocketHeader>(
            $"/api/registers/{registerId}/dockets/0", SorchaJson.Options);
        docket!.ProposerSignature.Should().BeEquivalentTo(proposer);

        var stored = await _client.GetFromJsonAsync<TransactionModel>(
            $"/api/registers/{registerId}/transactions/{tx.TxId}", SorchaJson.Options);
        stored!.Signatures.Should().ContainSingle().Which.Should().BeEquivalentTo(signer);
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
