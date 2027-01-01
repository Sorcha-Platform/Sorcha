// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Models;
using Sorcha.Peer.Service.Replication;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Wallet.Contracts.Constants;

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// SEC-016 PR 10 / 11b. Once the ledger persists <see cref="DocketHeader.ProposerSignature"/>, the Peer's
/// cached docket (a serialised <see cref="DocketModel"/>) carries it in the LEDGER shape
/// (<see cref="LedgerSignature"/>: <c>signature</c>, base64url), and the Peer carries it onto the replica.
/// PR 10 carried it unenforced because the genesis docket was signed with the system wallet's primary key;
/// PR 11b moves genesis onto <c>sorcha:docket-signing</c> and ENFORCES the check: the signature must verify,
/// by an Active docket-signing key on the register's roster, under the algorithm the roster records.
/// These run the REAL <see cref="DocketFinalizationService"/> and the REAL <see cref="CryptoModule"/>.
/// </summary>
public class DocketFinalizationLedgerProposerSignatureTests
{
    private readonly Mock<IRegisterServiceClient> _registerClient = new();
    private readonly RegisterCache _registerCache = new(new Mock<ILogger<RegisterCache>>().Object);
    private readonly ValidatorKeyCache _keyCache = new(new Mock<ILogger<ValidatorKeyCache>>().Object);
    private readonly DocketFinalizationService _service;
    private readonly CryptoModule _crypto = new();

    public DocketFinalizationLedgerProposerSignatureTests()
    {
        var services = new ServiceCollection();
        services.AddScoped<IRegisterServiceClient>(_ => _registerClient.Object);
        var scopeFactory = services.BuildServiceProvider().GetRequiredService<IServiceScopeFactory>();

        _registerClient
            .Setup(c => c.WriteDocketAsync(It.IsAny<DocketModel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _service = new DocketFinalizationService(
            new Mock<ILogger<DocketFinalizationService>>().Object,
            scopeFactory,
            _keyCache,
            _registerCache,
            _crypto,
            new DocketHasher(new HashProvider()));
    }

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task LedgerShapedProposerSignature_ByARosterKey_IsAcceptedAndCarriedToTheReplica(WalletNetworks network)
    {
        var (docket, _, keys) = await SignedDocketAsync("reg-ledger-ok", network, tamper: false);
        GenesisRoster("reg-ledger-ok", docket, Entry(keys, network));

        var record = await _service.FinalizeAsync("reg-ledger-ok", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        _registerClient.Verify(c => c.WriteDocketAsync(
            It.Is<DocketModel>(d => d.ReplicatedFromPeer && d.ProposerSignature != null
                && d.ProposerSignature.Algorithm == AlgorithmMapper.ToAlgorithmName(network)
                && d.ProposerSignature.Signature.Length > 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task TamperedLedgerShapedProposerSignature_IsRefused()
    {
        // This pinned the PR 10 DEFERRAL (a tampered signature was finalized). PR 11b enforces it.
        var (docket, _, keys) = await SignedDocketAsync("reg-ledger-tampered", WalletNetworks.ED25519, tamper: true);
        GenesisRoster("reg-ledger-tampered", docket, Entry(keys, WalletNetworks.ED25519));

        var record = await _service.FinalizeAsync("reg-ledger-tampered", docket);

        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("Proposer signature");
        _registerClient.Verify(c => c.WriteDocketAsync(It.IsAny<DocketModel>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ProposerKeyNotOnTheRoster_IsRefused_EvenThoughTheSignatureVerifies()
    {
        var (docket, _, _) = await SignedDocketAsync("reg-ledger-stranger", WalletNetworks.ED25519, tamper: false);
        var someoneElse = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        GenesisRoster("reg-ledger-stranger", docket, Entry(someoneElse.PublicKey.Key!, WalletNetworks.ED25519));

        var record = await _service.FinalizeAsync("reg-ledger-stranger", docket);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task ProposerSignedWithABlueprintPublishKey_IsRefused()
    {
        // IsAuthorizedSigner (the legacy-shape check) accepts ANY roster key. The ledger check is purpose-keyed.
        var (docket, _, keys) = await SignedDocketAsync("reg-ledger-publisher", WalletNetworks.ED25519, tamper: false);
        var other = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        GenesisRoster("reg-ledger-publisher", docket,
            Entry(keys, WalletNetworks.ED25519, SorchaDerivationPaths.BlueprintPublish),
            Entry(other.PublicKey.Key!, WalletNetworks.ED25519));

        var record = await _service.FinalizeAsync("reg-ledger-publisher", docket);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task ProposerAlgorithmDisagreesWithTheRoster_IsRefused()
    {
        var (docket, _, keys) = await SignedDocketAsync("reg-ledger-mislabel", WalletNetworks.ED25519, tamper: false);
        GenesisRoster("reg-ledger-mislabel", docket, Entry(keys, WalletNetworks.NISTP256));

        var record = await _service.FinalizeAsync("reg-ledger-mislabel", docket);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task ARosterChangeSealedInADocket_GovernsTheNextDocket()
    {
        // The roster is not frozen at genesis: validator B, added by a control transaction in docket 1,
        // proposes docket 2. Without the roster advancing with the chain, enforcement would stall replication
        // at the first roster change.
        const string registerId = "reg-ledger-roster-change";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);

        var docket1 = await SignedBySync(registerId, 1, genesis.DocketHash, a);
        GenesisRoster(registerId, docket1,
            Entry(a.PublicKey.Key!, WalletNetworks.ED25519), Entry(b.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        var docket2 = await SignedBySync(registerId, 2, docket1.DocketHash, b);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(docket2);

        var record = await _service.FinalizeAsync(registerId, docket2);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
    }

    [Fact]
    public async Task RosterAdvancedAtFinalize_SurvivesTheCacheLosingThatDocket()
    {
        // Isolates the advance-on-finalize path: once docket 1 is finalized its roster is remembered, even if
        // the cache (which the on-miss refresh reads) no longer holds docket 1.
        const string registerId = "reg-ledger-advance-only";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);
        var docket1 = await SignedBySync(registerId, 1, genesis.DocketHash, a);
        GenesisRoster(registerId, docket1,
            Entry(a.PublicKey.Key!, WalletNetworks.ED25519), Entry(b.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        _registerCache.Remove(registerId);
        var docket2 = await SignedBySync(registerId, 2, docket1.DocketHash, b);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(docket2);

        (await _service.FinalizeAsync(registerId, docket2)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task RosterChangeWhoseTransactionArrivedLate_IsFoundByTheOnMissRefresh()
    {
        // Isolates the on-miss refresh: docket 1 was finalized before its control transaction reached the
        // cache, so nothing was advanced then. When B proposes docket 2 the Peer looks again.
        const string registerId = "reg-ledger-refresh-only";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);
        var docket1 = await SignedBySync(registerId, 1, genesis.DocketHash, a);
        GenesisRoster(registerId, docket1, cacheTransaction: false,
            Entry(a.PublicKey.Key!, WalletNetworks.ED25519), Entry(b.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, docket1)).Status.Should().Be(FinalizationStatus.Finalized);

        TransactionArrives(registerId, "control-1");
        var docket2 = await SignedBySync(registerId, 2, docket1.DocketHash, b);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(docket2);

        (await _service.FinalizeAsync(registerId, docket2)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task ARejectedDocketsRoster_IsNeverAdopted()
    {
        // Review finding: dockets enter the cache BEFORE they are finalized. A relay sends a forged docket 1
        // whose control transaction adds its own key X (refused — X is not on the roster), then docket 2
        // signed by X. The on-miss refresh must not take a roster from the refused docket 1.
        const string registerId = "reg-ledger-poison";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var x = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);

        var forged1 = await SignedBySync(registerId, 1, genesis.DocketHash, x);
        GenesisRoster(registerId, forged1, Entry(x.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, forged1)).Status.Should().Be(FinalizationStatus.Rejected);

        var forged2 = await SignedBySync(registerId, 2, forged1.DocketHash, x);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(forged2);

        var record = await _service.FinalizeAsync(registerId, forged2);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task AfterARestart_TheRosterIsReadFromTheLocalRegister_NotJustGenesis()
    {
        // Review finding: a restarted Peer rebuilds only the GENESIS roster, and its cache no longer holds the
        // docket that added validator B. It must read the current roster from its own Register (the chain it
        // has already finalized) before refusing B's docket, or replication stalls.
        const string registerId = "reg-ledger-restart";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        _keyCache.ExtractFromControlRecord(registerId, Control(Entry(a.PublicKey.Key!, WalletNetworks.ED25519)));
        _registerClient
            .Setup(c => c.GetControlTransactionsAsync(registerId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int page, int _, CancellationToken _) => new TransactionPage
            {
                Page = page,
                PageSize = 100,
                Total = 2,
                Transactions = page == 1
                    ?
                    [
                        ControlTx(registerId, 0, Control(Entry(a.PublicKey.Key!, WalletNetworks.ED25519))),
                        ControlTx(registerId, 4, Control(Entry(a.PublicKey.Key!, WalletNetworks.ED25519),
                            Entry(b.PublicKey.Key!, WalletNetworks.ED25519))),
                    ]
                    : [],
            });

        var docket5 = await SignedBySync(registerId, 5, new string('4', 64), b);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(docket5);

        var record = await _service.FinalizeAsync(registerId, docket5);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
    }

    [Fact]
    public async Task TheLocalRegistersRoster_FromTheDocketItself_IsNotUsedToJudgeIt()
    {
        // The Register fallback reads only control transactions sealed BEFORE the docket under check.
        const string registerId = "reg-ledger-register-self";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        _keyCache.ExtractFromControlRecord(registerId, Control(Entry(a.PublicKey.Key!, WalletNetworks.ED25519)));
        _registerClient
            .Setup(c => c.GetControlTransactionsAsync(registerId, It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, int page, int _, CancellationToken _) => new TransactionPage
            {
                Page = page, PageSize = 100, Total = 1,
                Transactions = page == 1
                    ? [ControlTx(registerId, 5, Control(Entry(a.PublicKey.Key!, WalletNetworks.ED25519),
                        Entry(b.PublicKey.Key!, WalletNetworks.ED25519)))]
                    : [],
            });

        var docket5 = await SignedBySync(registerId, 5, new string('4', 64), b);
        _registerCache.GetOrCreate(registerId).AddOrUpdateDocket(docket5);

        (await _service.FinalizeAsync(registerId, docket5)).Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task GenesisDocketArrivingBeforeItsControlTransaction_IsRefused_ThenFinalizedOnRetry()
    {
        // Ordering: docket 0 reached the Peer before its control transaction. Refused (no roster to judge the
        // proposer), not lost — RegisterReplicationService retries un-finalized dockets on its next pass.
        const string registerId = "reg-ledger-late-genesis";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, cacheTransaction: false, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));

        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Rejected);

        TransactionArrives(registerId, "control-0");

        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);
    }

    [Fact]
    public async Task AValidatorNotYetOnTheRoster_CannotProposeTheDocketThatAddsIt()
    {
        // The roster a docket is judged against is the one BEFORE it: B cannot sign the docket that adds B.
        const string registerId = "reg-ledger-self-add";
        var a = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var b = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        var genesis = await SignedBySync(registerId, 0, null, a);
        GenesisRoster(registerId, genesis, Entry(a.PublicKey.Key!, WalletNetworks.ED25519));
        (await _service.FinalizeAsync(registerId, genesis)).Status.Should().Be(FinalizationStatus.Finalized);

        var docket1 = await SignedBySync(registerId, 1, genesis.DocketHash, b);
        GenesisRoster(registerId, docket1,
            Entry(a.PublicKey.Key!, WalletNetworks.ED25519), Entry(b.PublicKey.Key!, WalletNetworks.ED25519));

        var record = await _service.FinalizeAsync(registerId, docket1);

        record.Status.Should().Be(FinalizationStatus.Rejected);
    }

    [Fact]
    public async Task CachedLedgerShapedGenesisDocket_IsNotTakenAsTheRoster()
    {
        // The roster fallback (ValidatorKeyCache.ExtractFromGenesisDocket) reads docket 0's
        // ProposerSignature. With the genesis docket cached, no control transaction, and the ledger
        // shape present, it must neither throw nor cache docket 0's signer (the system wallet's PRIMARY
        // key) as the roster: the next docket is then refused for want of a roster, as it was when
        // docket 0 carried no proposer signature at all.
        var (genesis, _, _) = await SignedDocketAsync("reg-genesis-cached", WalletNetworks.ED25519, tamper: false);
        _registerCache.GetOrCreate("reg-genesis-cached").AddOrUpdateDocket(genesis);
        var next = new CachedDocket
        {
            RegisterId = "reg-genesis-cached",
            Version = 1,
            Data = JsonSerializer.SerializeToUtf8Bytes(new { DocketNumber = 1 }),
            DocketHash = new string('1', 64),
            PreviousHash = genesis.DocketHash,
            TransactionIds = [],
        };

        var record = await _service.FinalizeAsync("reg-genesis-cached", next);

        _keyCache.HasKey("reg-genesis-cached").Should().BeFalse("docket 0's proposer key is not a validator roster");
        record.Status.Should().Be(FinalizationStatus.Rejected);
        record.ErrorMessage.Should().Contain("validator key not available");
    }

    [Fact]
    public async Task DocketWithoutProposerSignature_IsStillAccepted_AsBefore()
    {
        // A docket from a register that predates PR 10 has no element at all (omit-when-null).
        var (docket, _, _) = await SignedDocketAsync("reg-legacy", WalletNetworks.ED25519, tamper: false, omitSignature: true);

        var record = await _service.FinalizeAsync("reg-legacy", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        _registerClient.Verify(c => c.WriteDocketAsync(
            It.Is<DocketModel>(d => d.ProposerSignature == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task<(CachedDocket Docket, DocketModel Model, byte[] PublicKey)> SignedDocketAsync(
        string registerId, WalletNetworks network, bool tamper, bool omitSignature = false)
    {
        var createdAt = new DateTimeOffset(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);
        var merkleRoot = new string('f', 64);
        var docketHash = new DocketHasher(new HashProvider())
            .ComputeDocketHash(registerId, 0, null, merkleRoot, createdAt);

        var keys = (await _crypto.GenerateKeySetAsync(network)).Value!;
        var signature = (await _crypto.SignAsync(
            Convert.FromHexString(docketHash), (byte)network, keys.PrivateKey.Key!)).Value!;
        if (tamper)
            signature[0] ^= 0xFF;

        var model = new DocketModel
        {
            DocketId = docketHash,
            RegisterId = registerId,
            DocketNumber = 0,
            PreviousHash = null,
            DocketHash = docketHash,
            CreatedAt = createdAt,
            Transactions = [],
            ProposerValidatorId = "validator-1",
            MerkleRoot = merkleRoot,
            ProposerSignature = omitSignature ? null : new LedgerSignature
            {
                Algorithm = AlgorithmMapper.ToAlgorithmName(network),
                PublicKey = Base64Url.EncodeToString(keys.PublicKey.Key!),
                Signature = Base64Url.EncodeToString(signature),
            },
        };

        // Exactly how RelayMessageHandler / RegisterSyncGrpcService fill CachedDocket.Data.
        var data = JsonSerializer.SerializeToUtf8Bytes(model);
        if (omitSignature)
            Encoding.UTF8.GetString(data).Should().NotContain("ProposerSignature", "omit-when-null on DocketModel");

        return (new CachedDocket
        {
            RegisterId = registerId,
            Version = 0,
            Data = data,
            DocketHash = docketHash,
            PreviousHash = null,
            TransactionIds = [],
            CreatedAt = createdAt,
        }, model, keys.PublicKey.Key!);
    }

    private async Task<CachedDocket> SignedBySync(
        string registerId, long number, string? previousHash, Sorcha.Cryptography.Models.KeySet proposer)
    {
        var createdAt = new DateTimeOffset(2026, 12, 1, 10, 30, (int)number, TimeSpan.Zero);
        var merkleRoot = new string('f', 64);
        var docketHash = new DocketHasher(new HashProvider())
            .ComputeDocketHash(registerId, number, previousHash, merkleRoot, createdAt);
        var signature = (await _crypto.SignAsync(
            Convert.FromHexString(docketHash), (byte)WalletNetworks.ED25519, proposer.PrivateKey.Key!)).Value!;

        var model = new DocketModel
        {
            DocketId = docketHash, RegisterId = registerId, DocketNumber = number, PreviousHash = previousHash,
            DocketHash = docketHash, CreatedAt = createdAt, Transactions = [], ProposerValidatorId = "validator-1",
            MerkleRoot = merkleRoot,
            ProposerSignature = new LedgerSignature
            {
                Algorithm = "ED25519",
                PublicKey = Base64Url.EncodeToString(proposer.PublicKey.Key!),
                Signature = Base64Url.EncodeToString(signature),
            },
        };

        return new CachedDocket
        {
            RegisterId = registerId, Version = number, Data = JsonSerializer.SerializeToUtf8Bytes(model),
            DocketHash = docketHash, PreviousHash = previousHash, TransactionIds = [], CreatedAt = createdAt,
        };
    }

    private static ValidatorRosterEntry Entry(
        byte[] publicKey, WalletNetworks network, string context = SorchaDerivationPaths.DocketSigning) => new()
    {
        ValidatorId = "ws1-node",
        PublicKey = Convert.ToBase64String(publicKey),
        Algorithm = SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(AlgorithmMapper.ToAlgorithmName(network)),
        DerivationContext = context,
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = DateTimeOffset.UtcNow,
    };

    /// <summary>
    /// Puts a roster-bearing control transaction into <paramref name="docket"/> in the register cache — the
    /// wire shape the Peer receives (canonical TransactionModel JSON, base64url payload).
    /// </summary>
    private void GenesisRoster(string registerId, CachedDocket docket, params ValidatorRosterEntry[] entries) =>
        GenesisRoster(registerId, docket, cacheTransaction: true, entries);

    private void GenesisRoster(
        string registerId, CachedDocket docket, bool cacheTransaction, params ValidatorRosterEntry[] entries)
    {
        var control = new RegisterControlRecord
        {
            RegisterId = "0123456789abcdef0123456789abcdef",
            Name = "r",
            CreatedAt = DateTimeOffset.UtcNow,
            Validators = new ValidatorRoster { Validators = [.. entries], Version = (int)docket.Version + 1 },
        };
        var txId = $"control-{docket.Version}";
        var tx = new TransactionModel
        {
            RegisterId = registerId,
            TxId = txId,
            MetaData = new TransactionMetaData { TransactionType = Sorcha.Register.Models.Enums.TransactionType.Control },
            Payloads = [new PayloadModel { Data = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(control)) }],
        };

        var entry = _registerCache.GetOrCreate(registerId);
        var cached = new CachedTransaction
        {
            TransactionId = txId,
            RegisterId = registerId,
            Data = JsonSerializer.SerializeToUtf8Bytes(tx, RegisterSerializationOptions.Canonical),
        };
        if (cacheTransaction)
            entry.AddOrUpdateTransaction(cached);
        else
            _lateTransactions[txId] = cached;
        docket.TransactionIds.Add(txId);
        entry.AddOrUpdateDocket(docket);
    }

    private readonly Dictionary<string, CachedTransaction> _lateTransactions = new();

    private static RegisterControlRecord Control(params ValidatorRosterEntry[] entries) => new()
    {
        RegisterId = "0123456789abcdef0123456789abcdef",
        Name = "r",
        CreatedAt = DateTimeOffset.UtcNow,
        Validators = new ValidatorRoster { Validators = [.. entries], Version = entries.Length },
    };

    /// <summary>A control transaction as the local Register returns it from its governance history.</summary>
    private static TransactionModel ControlTx(string registerId, ulong docketNumber, RegisterControlRecord control) => new()
    {
        RegisterId = registerId,
        TxId = $"control-at-{docketNumber}",
        DocketNumber = docketNumber,
        MetaData = new TransactionMetaData { TransactionType = Sorcha.Register.Models.Enums.TransactionType.Control },
        Payloads = [new PayloadModel { Data = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(control)) }],
    };

    private void TransactionArrives(string registerId, string txId) =>
        _registerCache.GetOrCreate(registerId).AddOrUpdateTransaction(_lateTransactions[txId]);
}
