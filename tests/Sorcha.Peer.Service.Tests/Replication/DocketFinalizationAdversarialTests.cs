// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Models;
using Sorcha.Peer.Service.Replication;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.ServiceClients.Register;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// SEC-016 PR 11b adversarial review. The Register never refuses a REPLICATED docket write (its signer-identity
/// gate records and accepts), so <see cref="DocketFinalizationService"/> is the only gate a relay's dockets pass
/// through. Each test is a relay attack, run against the REAL service, the REAL <see cref="CryptoModule"/>, the
/// real hasher and Merkle tree, and a local-Register double that stores exactly what the Peer writes.
/// </summary>
public sealed class DocketFinalizationAdversarialTests
{
    private readonly ReplicatedChain _chain = new();
    private string _registerId => _chain.RegisterId;
    private RegisterCache _cache => _chain.Cache;
    private DocketFinalizationService _service => _chain.Service;

    private Task<ReplicatedChain.Keys> KeysAsync() => _chain.KeysAsync();
    private static ValidatorRosterEntry Signer(ReplicatedChain.Keys k) => ReplicatedChain.Signer(k);
    private static RegisterControlRecord Roster(params ValidatorRosterEntry[] e) => ReplicatedChain.Roster(e);
    private static TransactionModel ControlTx(RegisterControlRecord r, string? txId = null, string? payloadHash = null, DateTime? timeStamp = null)
        => ReplicatedChain.ControlTx(r, txId, payloadHash, timeStamp);
    private CachedTransaction Cached(TransactionModel tx) => _chain.Cached(tx);
    private Task SealGenesisAsync(params ReplicatedChain.Keys[] s) => _chain.SealGenesisAsync(s);
    private Task SealGenesisWithRosterAsync(ReplicatedChain.Keys p, RegisterControlRecord r) => _chain.SealGenesisWithRosterAsync(p, r);
    private void Restart() => _chain.Restart();
    private Dictionary<long, DocketModel> RegisterDockets => _chain.Register.Dockets;

    private Task<CachedDocket> DocketAsync(
        long number, ReplicatedChain.Keys proposer, IReadOnlyList<TransactionModel>? transactions = null,
        string? previousHash = "", bool stripSignature = false, bool omitMerkleRoot = false,
        bool omitCreatedAt = false, bool legacyShape = false, bool seal = true, bool tamperSignature = false) =>
        _chain.DocketAsync(number, proposer, transactions, previousHash, stripSignature, omitMerkleRoot,
            omitCreatedAt, legacyShape, seal, tamperSignature);

    // ---------------------------------------------------------------- P6: fail-opens

    [Fact]
    public async Task P6_AStrippedProposerSignature_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, stripSignature: true);

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P6_AMissingMerkleRoot_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, omitMerkleRoot: true);

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P6_AMissingCreatedAt_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, omitCreatedAt: true);

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P6_DocketDataThatIsNotJson_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var good = await DocketAsync(1, a);
        var garbled = new CachedDocket
        {
            RegisterId = _registerId, Version = 1, Data = Encoding.UTF8.GetBytes("{not json"),
            DocketHash = good.DocketHash, PreviousHash = good.PreviousHash, TransactionIds = [],
        };
        _cache.GetOrCreate(_registerId).AddOrUpdateDocket(garbled);

        (await _service.FinalizeAsync(_registerId, garbled)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P6_APreviousDocketThisNodeDoesNotHold_IsRefused()
    {
        // Docket 5 arrives with nothing before it sealed locally: the chain link cannot be checked.
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var docket5 = await DocketAsync(5, a, previousHash: new string('4', 64));

        (await _service.FinalizeAsync(_registerId, docket5)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    // ---------------------------------------------------------------- P5: legacy shape

    [Fact]
    public async Task P5_ALegacyShapedProposerSignature_ByAnOffPurposeRosterKey_IsRefused()
    {
        // Adding `signatureValue` routed the check to the legacy path, which accepted ANY roster key — here
        // the node's blueprint-publish key — with no purpose or algorithm check.
        var a = await KeysAsync();
        var publisher = await KeysAsync();
        var publishing = Signer(publisher);
        publishing.DerivationContext = SorchaDerivationPaths.BlueprintPublish;
        await SealGenesisWithRosterAsync(a, Roster(Signer(a), publishing));
        var docket1 = await DocketAsync(1, publisher, legacyShape: true);

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P5_ALegacyShapedGenesisWithNoRoster_IsRefused()
    {
        // ...and checked nothing at all when no key was cached: a docket 0 with no control transaction and a
        // legacy-shaped signature by any key.
        var docket0 = await DocketAsync(0, await KeysAsync(), previousHash: null, legacyShape: true);

        (await _service.FinalizeAsync(_registerId, docket0)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    // ---------------------------------------------------------------- P1/P2: roster from unbound content

    [Fact]
    public async Task P1_ARelayResendingAFinalizedDocketWithAForgedControlTransaction_CannotInstallItsKey()
    {
        var a = await KeysAsync();
        var x = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a);
        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        // The relay overwrites the cached docket 1 so its TransactionIds name a forged control tx adding X.
        var forgedControl = ControlTx(Roster(Signer(a), Signer(x)));
        _cache.GetOrCreate(_registerId).AddOrUpdateTransaction(Cached(forgedControl));
        _cache.GetOrCreate(_registerId).AddOrUpdateDocket(new CachedDocket
        {
            RegisterId = _registerId, Version = 1, Data = docket1.Data, DocketHash = docket1.DocketHash,
            PreviousHash = docket1.PreviousHash, TransactionIds = [forgedControl.TxId],
        });

        var forged2 = await DocketAsync(2, x);
        (await _service.FinalizeAsync(_registerId, forged2)).Status.Should().Be(FinalizationStatus.Rejected);

        // ...and the honest proposer is not stalled by the attempt.
        var honest2 = await DocketAsync(2, a);
        (await _service.FinalizeAsync(_registerId, honest2)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task P1_ADocketWhoseTransactionsDoNotReproduceItsMerkleRoot_IsRefused()
    {
        // The proposer signed a docket over transaction T; the relay substitutes T' under the same id.
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var control = ControlTx(Roster(Signer(a)));
        var docket1 = await DocketAsync(1, a, transactions: [control]);
        var substitute = ControlTx(Roster(Signer(a), Signer(await KeysAsync())), txId: control.TxId);
        _cache.GetOrCreate(_registerId).AddOrUpdateTransaction(Cached(substitute));

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P1_AControlPayloadThatDoesNotHashToItsPayloadHash_IsRefused()
    {
        // The leaf commits to the payload HASH, not the data. A relay keeping the hash but swapping the data
        // must not get its roster read.
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var control = ControlTx(Roster(Signer(a)));
        var docket1 = await DocketAsync(1, a, transactions: [control]);
        var swapped = ControlTx(Roster(Signer(a), Signer(await KeysAsync())), txId: control.TxId,
            payloadHash: control.Payloads[0].Hash, timeStamp: control.TimeStamp);
        _cache.GetOrCreate(_registerId).AddOrUpdateTransaction(Cached(swapped));

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    // ---------------------------------------------------------------- P3: roster as of N-1, monotonic

    [Fact]
    public async Task P3_AfterARestart_AKeyRemovedAfterGenesis_IsNoLongerAccepted()
    {
        var a = await KeysAsync();
        var k = await KeysAsync();
        await SealGenesisAsync(a, k);
        var docket1 = await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a)))]); // removes K
        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        Restart();
        var byK = await DocketAsync(2, k);

        (await _service.FinalizeAsync(_registerId, byK)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task P3_AnOldNumberedDocketByAnUnknownKey_DoesNotRollTheRosterBack()
    {
        var a = await KeysAsync();
        var b = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a), Signer(b)))]); // adds B
        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        var rogue1 = await DocketAsync(1, await KeysAsync());
        await _service.FinalizeAsync(_registerId, rogue1);

        var byB = await DocketAsync(2, b);
        (await _service.FinalizeAsync(_registerId, byB)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    // ---------------------------------------------------------------- P4: cold cache prefers the relay's genesis

    [Fact]
    public async Task P4_OnAColdCache_TheLocalRegistersSealedGenesis_OutranksTheRelaysDocketZero()
    {
        var a = await KeysAsync();
        var x = await KeysAsync();
        await SealGenesisAsync(a);

        Restart();
        // The relay caches its own docket 0 whose control tx names X, then sends docket 1 signed by X.
        var relayGenesisControl = ControlTx(Roster(Signer(x)));
        var relayGenesis = await DocketAsync(0, x, transactions: [relayGenesisControl], previousHash: null);
        var byX = await DocketAsync(1, x, previousHash: relayGenesis.DocketHash);

        (await _service.FinalizeAsync(_registerId, byX)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    // ---------------------------------------------------------------- ported from PR 10 / 11b (real content now)

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task AProposerSignatureByARosterKey_IsAccepted_AndCarriedToTheReplica(WalletNetworks network)
    {
        var a = await _chain.KeysAsync(network);
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a);

        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);
        var written = RegisterDockets[1];
        written.ReplicatedFromPeer.Should().BeTrue();
        written.ProposerSignature!.Algorithm.Should().Be(AlgorithmMapper.ToAlgorithmName(network));
        written.ProposerSignature.Signature.Should().NotBeEmpty();
    }

    [Fact]
    public async Task ATamperedProposerSignature_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, tamperSignature: true);

        (await _service.FinalizeAsync(_registerId, docket1)).ErrorMessage.Should().Contain("Proposer signature");
        RegisterDockets.Should().NotContainKey(1);
    }

    [Fact]
    public async Task AProposerKeyNotOnTheRoster_IsRefused_EvenThoughTheSignatureVerifies()
    {
        var a = await KeysAsync();
        await SealGenesisAsync(a);

        (await _service.FinalizeAsync(_registerId, await DocketAsync(1, await KeysAsync()))).Status
            .Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task ALedgerShapedSignatureByABlueprintPublishKey_IsRefused()
    {
        var a = await KeysAsync();
        var publisher = await KeysAsync();
        await SealGenesisWithRosterAsync(a, Roster(Signer(a), ReplicatedChain.Signer(publisher, SorchaDerivationPaths.BlueprintPublish)));

        (await _service.FinalizeAsync(_registerId, await DocketAsync(1, publisher))).Status
            .Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task AProposerWhoseAlgorithmDisagreesWithTheRoster_IsRefused()
    {
        var a = await KeysAsync();
        await SealGenesisWithRosterAsync(a, Roster(Signer(a)));
        var b = await KeysAsync();
        var bMislabelled = Signer(b);
        bMislabelled.Algorithm = SignatureAlgorithm.NISTP256;
        var docket1 = await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a), bMislabelled))]);
        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        (await _service.FinalizeAsync(_registerId, await DocketAsync(2, b))).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task ARosterChangeSealedInADocket_GovernsTheNextDocket()
    {
        var a = await KeysAsync();
        var b = await KeysAsync();
        await SealGenesisAsync(a);
        (await _service.FinalizeAsync(_registerId,
            await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a), Signer(b)))]))).Status
            .Should().Be(FinalizationStatus.Finalized);

        (await _service.FinalizeAsync(_registerId, await DocketAsync(2, b))).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task AValidatorNotYetOnTheRoster_CannotProposeTheDocketThatAddsIt()
    {
        var a = await KeysAsync();
        var b = await KeysAsync();
        await SealGenesisAsync(a);
        var selfAdd = await DocketAsync(1, b, transactions: [ControlTx(Roster(Signer(a), Signer(b)))]);

        (await _service.FinalizeAsync(_registerId, selfAdd)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task AGenesisDocketArrivingBeforeItsControlTransaction_IsRefused_ThenFinalizedOnRetry()
    {
        // RegisterReplicationService retries un-finalized dockets on its next pass [read].
        var a = await KeysAsync();
        var control = ControlTx(Roster(Signer(a)));
        var genesis = await DocketAsync(0, a, transactions: [control], previousHash: null, seal: false);
        _cache.GetOrCreate(_registerId).AddOrUpdateDocket(genesis);

        var early = await _service.FinalizeAsync(_registerId, genesis);
        early.Status.Should().Be(FinalizationStatus.Rejected);
        early.ErrorMessage.Should().Contain("not held yet", "an operator must be able to tell 'retry' from 'tampered'");

        _cache.GetOrCreate(_registerId).AddOrUpdateTransaction(Cached(control));
        (await _service.FinalizeAsync(_registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task ADifferentDocketAtAFinalizedHeight_IsAConflict_NotASuccess()
    {
        // The record was keyed by height alone, so any re-send at a finalized height read as finalized.
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        (await _service.FinalizeAsync(_registerId, await DocketAsync(1, a))).Status.Should().Be(FinalizationStatus.Finalized);

        var other1 = await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a)))]);
        var record = await _service.FinalizeAsync(_registerId, other1);

        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("already finalized at this height");
    }

    [Fact]
    public async Task P4_ARelaysDifferentDocketZero_IsRefused_NotCountedAsFinalized()
    {
        // After a restart the relay offers its own docket 0 (roster X, signed by X). The local Register's sealed
        // genesis outranks it, and a different docket at a height already held is a conflict — not the
        // "duplicate write ⇒ finalized" answer a 409 used to produce.
        var a = await KeysAsync();
        var x = await KeysAsync();
        await SealGenesisAsync(a);
        Restart();

        var relayGenesis = await DocketAsync(0, x, transactions: [ControlTx(Roster(Signer(x)))], previousHash: null);
        var record = await _service.FinalizeAsync(_registerId, relayGenesis);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task WhenTheGovernanceHistoryDoesNotListTheGenesis_TheSealedGenesisRosterIsUsed()
    {
        // A Register whose history endpoint lists no genesis control transaction: the roster as of docket 0 is
        // then read from the local Register's sealed docket 0 — never from anything the relay cached.
        var a = await KeysAsync();
        await SealGenesisAsync(a);
        _chain.Register.HideControlHistory = true;

        (await _service.FinalizeAsync(_registerId, await DocketAsync(1, a))).Status.Should().Be(FinalizationStatus.Finalized);
    }

    // ---------------------------------------------------------------- the counterfactual

    [Fact]
    public async Task AnHonestChain_WithARosterChange_Replicates()
    {
        var a = await KeysAsync();
        var b = await KeysAsync();
        await SealGenesisAsync(a);
        var docket1 = await DocketAsync(1, a, transactions: [ControlTx(Roster(Signer(a), Signer(b)))]);
        (await _service.FinalizeAsync(_registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        Restart();
        var docket2 = await DocketAsync(2, b);
        var record = await _service.FinalizeAsync(_registerId, docket2);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        RegisterDockets[2].Transactions.Should().BeEmpty();
        RegisterDockets[1].Transactions.Should().ContainSingle().Which.Payloads.Should().NotBeEmpty(
            "the transaction written is the verified one, never an id-only stub");
    }

}
