// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Communication;
using Sorcha.Peer.Service.Connection;
using Sorcha.Peer.Service.Core;
using Sorcha.Peer.Service.Discovery;
using Sorcha.Peer.Service.Observability;
using Sorcha.Peer.Service.Replication;
using Sorcha.ServiceClients.Register;

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// #1474: a replica must report sync success only once a pulled docket is actually PERSISTED,
/// not merely pulled off the wire. These tests exercise
/// <see cref="RegisterReplicationService.FinalizeAndRecordAsync"/> — the single gate both pull
/// paths (direct gRPC <c>PullFullReplicaAsync</c> and relay <c>TryRelayBatchSyncAsync</c>) route
/// through before calling <see cref="RegisterSubscription.RecordSyncSuccess"/>. A real
/// <see cref="DocketFinalizationService"/> is wired in (mirroring
/// <c>DocketFinalizationServiceTests</c>) with only <see cref="IRegisterServiceClient.WriteDocketAsync"/>
/// mocked, so these tests exercise the actual finalization gate rather than a stand-in.
/// </summary>
public class RegisterReplicationServiceFinalizationTests : IAsyncDisposable
{
    // SEC-016 PR 11b review: a real chain (the Peer now recomputes the Merkle root and verifies the proposer
    // with real cryptography against the roster); the old fixture was a legacy-shaped docket with a literal
    // root and a mocked ICryptoModule that verified anything. Intent of every test is unchanged.
    private readonly ReplicatedChain _chain = new("reg-replication");
    private readonly RegisterCache _registerCache;
    private readonly DocketFinalizationService _finalizationService;
    private readonly RegisterReplicationService _service;
    private readonly PeerConnectionPool _connectionPool;
    private readonly PeerListManager _peerListManager;
    private readonly PeerServiceMetrics _metrics;
    private readonly PeerServiceActivitySource _activitySource;

    public RegisterReplicationServiceFinalizationTests()
    {
        var config = Options.Create(new PeerServiceConfiguration
        {
            NodeId = "test-node",
            PeerDiscovery = new PeerDiscoveryConfiguration(),
            SeedNodes = new SeedNodeConfiguration(),
            RegisterSync = new RegisterSyncConfiguration()
        });

        _peerListManager = new PeerListManager(new Mock<ILogger<PeerListManager>>().Object, config);

        var loggerFactoryMock = new Mock<ILoggerFactory>();
        loggerFactoryMock.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(new Mock<ILogger>().Object);

        _metrics = new PeerServiceMetrics();
        _activitySource = new PeerServiceActivitySource();

        _connectionPool = new PeerConnectionPool(
            new Mock<ILogger<PeerConnectionPool>>().Object,
            loggerFactoryMock.Object,
            _peerListManager,
            config,
            _metrics,
            _activitySource);

        _registerCache = _chain.Cache;

        var advertisementService = new RegisterAdvertisementService(
            new Mock<ILogger<RegisterAdvertisementService>>().Object, _peerListManager);

        _finalizationService = _chain.Service;

        _service = new RegisterReplicationService(
            new Mock<ILogger<RegisterReplicationService>>().Object,
            _connectionPool,
            _peerListManager,
            advertisementService,
            _registerCache,
            config,
            relayCommunication: null,
            docketFinalizationService: _finalizationService,
            scopeFactory: null);
    }

    [Fact]
    public async Task FinalizeAndRecordAsync_AllDocketsFinalize_RecordsSyncSuccess()
    {
        var registerId = _chain.RegisterId;
        await ChainAsync(2);
        var cacheEntry = _registerCache.GetOrCreate(registerId);

        var subscription = new RegisterSubscription
        {
            RegisterId = registerId,
            Mode = ReplicationMode.FullReplica,
            SyncState = RegisterSyncState.Syncing
        };

        var result = await _service.FinalizeAndRecordAsync(
            registerId, subscription, cacheEntry,
            totalDockets: 2, totalTransactions: 4, sourcePeerId: "peer-1", CancellationToken.None);

        result.Success.Should().BeTrue();
        subscription.ConsecutiveFailures.Should().Be(0);
        subscription.ErrorMessage.Should().BeNull();
        subscription.LastSyncedDocketVersion.Should().Be(1);
        _chain.Register.Writes.Should().Equal(0, 1);
    }

    /// <summary>
    /// The #1474 regression itself: the historical code called <c>RecordSyncSuccess</c> BEFORE the
    /// docket was ever handed to finalization, so a replica reported the watermark advanced (and,
    /// via the caller's state machine, SyncState transitioning toward FullyReplicated/"Synced")
    /// despite the Register Service refusing every write. This asserts the watermark does not move
    /// and a failure is recorded instead.
    /// </summary>
    [Fact]
    public async Task FinalizeAndRecordAsync_FinalizationFails_RecordsFailureNotSuccess()
    {
        var registerId = _chain.RegisterId;
        await ChainAsync(1);
        var cacheEntry = _registerCache.GetOrCreate(registerId);
        _chain.Register.WriteOverride = _ => false;

        var subscription = new RegisterSubscription
        {
            RegisterId = registerId,
            Mode = ReplicationMode.FullReplica,
            SyncState = RegisterSyncState.Syncing,
            LastSyncedDocketVersion = -1,
            ConsecutiveFailures = 0
        };

        var result = await _service.FinalizeAndRecordAsync(
            registerId, subscription, cacheEntry,
            totalDockets: 1, totalTransactions: 2, sourcePeerId: "peer-1", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("finalization failed");
        subscription.ConsecutiveFailures.Should().Be(1);
        subscription.ErrorMessage.Should().NotBeNullOrEmpty();
        subscription.LastSyncedDocketVersion.Should().Be(-1,
            "sync success must not be recorded when the docket was never actually persisted");
    }

    [Fact]
    public async Task FinalizeAndRecordAsync_SecondDocketFails_StopsAndDoesNotFinalizeLaterDockets()
    {
        var registerId = _chain.RegisterId;
        await ChainAsync(3);
        var cacheEntry = _registerCache.GetOrCreate(registerId);
        _chain.Register.WriteOverride = d => d.DocketNumber == 1 ? false : null;

        var subscription = new RegisterSubscription
        {
            RegisterId = registerId,
            Mode = ReplicationMode.FullReplica,
            SyncState = RegisterSyncState.Syncing
        };

        var result = await _service.FinalizeAndRecordAsync(
            registerId, subscription, cacheEntry,
            totalDockets: 3, totalTransactions: 6, sourcePeerId: "peer-1", CancellationToken.None);

        result.Success.Should().BeFalse();
        result.ErrorMessage.Should().Contain("Docket 1");
        _chain.Register.Writes.Should().Equal([0, 1],
            "docket 2 must not be attempted once docket 1's write fails — chain order matters");
    }

    [Fact]
    public async Task F4_AJunkDocketCachedAtAFinalizedHeight_DoesNotStopReplication()
    {
        // Review F4: RelayMessageHandler caches sync responses unfiltered and AddOrUpdateDocket overwrites by
        // height. A junk docket at an already-held height was a conflict that failed EVERY pass.
        var registerId = _chain.RegisterId;
        var a = await ChainAsync(2);
        var cacheEntry = _registerCache.GetOrCreate(registerId);
        var subscription = new RegisterSubscription
        {
            RegisterId = registerId, Mode = ReplicationMode.FullReplica, SyncState = RegisterSyncState.Syncing
        };
        (await _service.FinalizeAndRecordAsync(registerId, subscription, cacheEntry, 2, 0, "peer-1", CancellationToken.None))
            .Success.Should().BeTrue();

        // Junk at held height 1 (different content ⇒ different hash), then the honest docket 2.
        await _chain.DocketAsync(1, await _chain.KeysAsync(),
            transactions: [ReplicatedChain.ControlTx(ReplicatedChain.Roster(ReplicatedChain.Signer(a)))],
            previousHash: _chain.Register.Dockets[0].DocketHash);
        await _chain.DocketAsync(2, a, previousHash: _chain.Register.Dockets[1].DocketHash);

        var result = await _service.FinalizeAndRecordAsync(
            registerId, subscription, cacheEntry, 3, 0, "peer-1", CancellationToken.None);

        result.Success.Should().BeTrue(result.ErrorMessage);
        _chain.Register.Dockets.Should().ContainKey(2);
    }

    [Fact]
    public async Task FinalizeAndRecordAsync_NoFinalizationService_RecordsSuccessOnPullAlone()
    {
        // Optional dependency omitted (unit-test double / forward-only caller) — there is nothing to
        // persist through this path, so the pull itself is reported as success. This preserves the
        // pre-#1474 behaviour for that configuration; it is the finalizer-present case that changed.
        var registerId = "reg-no-finalizer";
        var serviceWithoutFinalizer = new RegisterReplicationService(
            new Mock<ILogger<RegisterReplicationService>>().Object,
            _connectionPool,
            _peerListManager,
            new RegisterAdvertisementService(new Mock<ILogger<RegisterAdvertisementService>>().Object, _peerListManager),
            _registerCache);

        var cacheEntry = _registerCache.GetOrCreate(registerId);
        var subscription = new RegisterSubscription
        {
            RegisterId = registerId,
            Mode = ReplicationMode.FullReplica,
            SyncState = RegisterSyncState.Syncing
        };

        var result = await serviceWithoutFinalizer.FinalizeAndRecordAsync(
            registerId, subscription, cacheEntry,
            totalDockets: 0, totalTransactions: 0, sourcePeerId: null, CancellationToken.None);

        result.Success.Should().BeTrue();
        subscription.ConsecutiveFailures.Should().Be(0);
    }

    /// <summary>
    /// Caches an honest chain of <paramref name="count"/> dockets (docket 0 carrying the roster), each linked to
    /// the one before, as a sync pull delivers them — nothing finalized yet.
    /// </summary>
    private async Task<ReplicatedChain.Keys> ChainAsync(int count)
    {
        var a = await _chain.KeysAsync();
        string? previous = null;
        for (var n = 0; n < count; n++)
        {
            var transactions = n == 0
                ? new[] { ReplicatedChain.ControlTx(ReplicatedChain.Roster(ReplicatedChain.Signer(a))) }
                : [];
            var docket = await _chain.DocketAsync(n, a, transactions, previousHash: previous);
            previous = docket.DocketHash;
        }

        return a;
    }

    public async ValueTask DisposeAsync()
    {
        await _connectionPool.DisposeAsync();
        _peerListManager.Dispose();
        _metrics.Dispose();
        _activitySource.Dispose();
    }
}
