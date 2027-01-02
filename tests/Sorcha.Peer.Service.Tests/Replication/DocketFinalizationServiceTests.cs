// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Sorcha.Peer.Service.Models;
using Sorcha.Peer.Service.Replication;
using Xunit;

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// <see cref="DocketFinalizationService"/> bookkeeping: writes, refusals, idempotency, Register failures.
/// </summary>
/// <remarks>
/// SEC-016 PR 11b review: these built a legacy-shaped docket with a literal Merkle root and a mocked
/// <c>ICryptoModule</c> that verified anything. The Peer now refuses the legacy shape, recomputes the Merkle root
/// from the held transactions and verifies with real cryptography against the roster, so the fixture is a real
/// chain (<see cref="ReplicatedChain"/>). Each test keeps its name and intent.
/// </remarks>
public class DocketFinalizationServiceTests
{
    private readonly ReplicatedChain _chain = new();

    [Fact]
    public async Task FinalizeAsync_ValidDocket_WritesToRegisterService()
    {
        var a = await _chain.KeysAsync();
        var genesis = await _chain.DocketAsync(0, a,
            transactions: [ReplicatedChain.ControlTx(ReplicatedChain.Roster(ReplicatedChain.Signer(a)))], previousHash: null);

        var record = await _chain.Service.FinalizeAsync(_chain.RegisterId, genesis);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        record.FinalizedAt.Should().NotBeNull();
        record.DocketNumber.Should().Be(0);
        record.RegisterId.Should().Be(_chain.RegisterId);
        _chain.Register.Writes.Should().Equal(0);
    }

    [Fact]
    public async Task FinalizeAsync_RegisterServiceRejects_StatusIsRejected()
    {
        var a = await _chain.KeysAsync();
        await _chain.SealGenesisAsync(a);
        _chain.Register.WriteOverride = _ => false;

        var record = await _chain.Service.FinalizeAsync(_chain.RegisterId, await _chain.DocketAsync(1, a));

        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("refused");
    }

    [Fact]
    public async Task FinalizeAsync_ChainBreak_Rejected()
    {
        var a = await _chain.KeysAsync();
        await _chain.SealGenesisAsync(a);

        var record = await _chain.Service.FinalizeAsync(_chain.RegisterId,
            await _chain.DocketAsync(1, a, previousHash: new string('e', 64)));

        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("Chain integrity");
    }

    [Fact]
    public async Task FinalizeAsync_AlreadyFinalized_ReturnsExisting()
    {
        var a = await _chain.KeysAsync();
        await _chain.SealGenesisAsync(a);
        var docket1 = await _chain.DocketAsync(1, a);

        var first = await _chain.Service.FinalizeAsync(_chain.RegisterId, docket1);
        var second = await _chain.Service.FinalizeAsync(_chain.RegisterId, docket1);

        first.Status.Should().Be(FinalizationStatus.Finalized);
        second.Status.Should().Be(FinalizationStatus.Finalized);
        _chain.Register.Writes.Count(n => n == 1).Should().Be(1, "the second call is skipped");
    }

    [Fact]
    public async Task FinalizeAsync_RegisterServiceDown_StatusRejectedWithError()
    {
        var a = await _chain.KeysAsync();
        await _chain.SealGenesisAsync(a);
        // The real client returns false on a transport error; a throw from elsewhere in the pipeline is still caught.
        _chain.Register.WriteOverride = _ => throw new HttpRequestException("Connection refused");

        var record = await _chain.Service.FinalizeAsync(_chain.RegisterId, await _chain.DocketAsync(1, a));

        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("Connection refused");
    }

    [Fact]
    public async Task FinalizeAsync_DocketTheRegisterAlreadyHolds_IsIdempotent()
    {
        // Was FinalizeAsync_DuplicateConflict_TreatedAsSuccess, which threw a 409 from the write. The real client
        // never throws on a 409 (it returns false) — review F9 — so the held docket is recognised before the write.
        var a = await _chain.KeysAsync();
        await _chain.SealGenesisAsync(a);
        var docket1 = await _chain.DocketAsync(1, a);
        (await _chain.Service.FinalizeAsync(_chain.RegisterId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);
        _chain.Restart();
        _chain.Cache.GetOrCreate(_chain.RegisterId).AddOrUpdateDocket(docket1);

        var record = await _chain.Service.FinalizeAsync(_chain.RegisterId, docket1);

        record.Status.Should().Be(FinalizationStatus.Finalized);
        record.FinalizedAt.Should().NotBeNull();
        _chain.Register.Writes.Count(n => n == 1).Should().Be(1);
    }

    [Fact]
    public void GetRecord_NonExistent_ReturnsNull()
    {
        _chain.Service.GetRecord("no-reg", 0).Should().BeNull();
    }

    [Fact]
    public void RecordCount_ReflectsState()
    {
        _chain.Service.RecordCount.Should().Be(0);
    }
}
