// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Grpc.Core;
using Grpc.Net.Client;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using MongoDB.Driver;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Constants;
using Sorcha.ServiceClients.Peer;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.GrpcServices;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Sorcha.Validator.Service.Tests.Services;
using Sorcha.Wallet.Contracts.Constants;
using Testcontainers.MongoDb;
using Xunit;
using ValidatorStatus = Sorcha.Validator.Service.Services.Interfaces.ValidatorStatus;
using VoteDecision = Sorcha.Register.Models.VoteDecision;

namespace Sorcha.Validator.Service.Tests.Consensus;

/// <summary>
/// SEC-016 PR 11c: a REAL multi-validator round. Three validators, each with its own real
/// <see cref="ValidationEngine"/>, its own real Mongo-backed <see cref="WalletSequenceRepository"/>, its own real
/// <see cref="ConsensusEngine"/> and real cryptography. The proposer's own gRPC client calls the confirmers'
/// real <see cref="ValidatorGrpcService"/> over in-process HTTP/2, so every docket crosses the actual proto
/// mapping and wire bytes. Nothing re-implements a rule.
/// </summary>
/// <remarks>
/// Before this PR no multi-validator docket could seal: the proto <c>Transaction</c> carried no sequence
/// number, so every confirmer reported <c>VAL_REPLAY_001</c> on every non-exempt transaction (PR 10e probe).
/// The proposer does not count its own approval (<c>approvals / validators</c>), so three validators are the
/// smallest set in which two confirmers can carry a docket past the default &gt; 50 % threshold.
/// <para>
/// Rules ON: structure, payload hash, signatures (incl. the <c>VAL_SIG_004</c> address anchor), signed-field
/// agreement, exemption authority (the real resolver), <b>chain</b> (predecessors served by each node's own
/// Register double), sequence replay, timing. Rules OFF: schema, blueprint conformance, governance rights,
/// file references, routing, crypto policy — each needs a published blueprint or governance state this
/// harness does not build; none reads the fields carried here.
/// </para>
/// </remarks>
[Trait("Category", "Docker")]
public sealed class MultiValidatorConsensusTests : IAsyncLifetime
{
    private const string RegisterId = "0123456789abcdef0123456789abcdef";
    private static readonly string PreviousHash = new('a', 64);
    private static readonly WalletUtilities Addresses = new();
    private static readonly JsonSerializerOptions CanonicalPayload = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly MongoDbContainer _mongo = new MongoDbBuilder().Build();
    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _hasher = new(new HashProvider());
    private readonly MerkleTree _merkle = new(new HashProvider());
    private readonly List<WebApplication> _hosts = [];
    private readonly byte[] _genesisAnchorKey = RandomNumberGenerator.GetBytes(32);

    /// <summary>What every node reads as the register's sealed roster — they share one chain.</summary>
    private AdminRoster? _sealedRoster;

    private IMongoClient _client = null!;
    private readonly Dictionary<string, TransactionModel> _sealedOnEveryNode = new();
    private bool _cDown;
    private string[] _peerIds = ["validator-a", "validator-b", "validator-c"];
    private Node _a = null!, _b = null!, _c = null!;
    private Keys _user = null!, _member = null!;

    public async ValueTask InitializeAsync()
    {
        await _mongo.StartAsync();
        _client = new MongoClient(_mongo.GetConnectionString());

        _user = await KeysAsync();
        _member = await KeysAsync();
        _a = await NodeAsync("validator-a");
        _b = await NodeAsync("validator-b");
        _c = await NodeAsync("validator-c");
        _sealedRoster = Roster();

        await HostAsync(_b);
        await HostAsync(_c);
        _a.Consensus.ChannelFactory = endpoint => GrpcChannel.ForAddress(endpoint, new GrpcChannelOptions
        {
            HttpHandler = endpoint == Endpoint(_c) && _cDown
                ? new UnreachableHandler()
                : (endpoint == Endpoint(_b) ? _b : _c).Server!.CreateHandler(),
        });
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var host in _hosts)
            await host.DisposeAsync();
        await _mongo.DisposeAsync();
    }

    [Fact]
    public async Task OrdinaryDockets_AreConfirmed_AndEachValidatorsSequenceStoreStaysInStep()
    {
        var first = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(first));

        var round1 = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, first));

        round1.Achieved.Should().BeTrue(Reasons(round1));
        round1.Votes.Should().HaveCount(2).And.OnlyContain(v => v.Decision == VoteDecision.Approve);

        var second = await UserTxAsync(sequence: 2);
        Accepted(await _a.Engine.ValidateTransactionAsync(second));

        var round2 = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(6, second));

        round2.Achieved.Should().BeTrue(Reasons(round2));
        foreach (var node in new[] { _a, _b, _c })
            (await node.Sequences.GetSequenceNumberAsync(RegisterId, UserAddress)).Should().Be(2UL, node.Id);
    }

    [Fact]
    public async Task TheSameDocketVotedOnTwice_IsApprovedBothTimes()
    {
        // A retry, or RequestVote followed by ValidateDocket, re-validates the same transaction on the same
        // node. Consuming the sequence number again would refuse the docket's own transaction the second time.
        var tx = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(tx));
        var docket = await DocketAsync(5, tx);

        (await _a.Consensus.AchieveConsensusAsync(docket)).Achieved.Should().BeTrue();
        var again = await _a.Consensus.AchieveConsensusAsync(docket);

        again.Achieved.Should().BeTrue(Reasons(again));
    }

    [Fact]
    public async Task ADifferentTransactionReusingASequenceNumber_IsRefusedByTheConfirmers()
    {
        var original = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(original));
        (await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, original))).Achieved.Should().BeTrue();

        // A second, different signed transaction claiming the same number. (The proposer would refuse it on
        // submission; a dishonest proposer proposing it anyway is what the confirmers are for.)
        var replay = await UserTxAsync(sequence: 1);

        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(6, replay));

        round.Achieved.Should().BeFalse();
        round.Votes.Should().OnlyContain(v => v.Decision == VoteDecision.Reject);
        round.Votes.Should().OnlyContain(v => v.RejectionReason!.Contains("Sequence number 1 is invalid"));
    }

    [Fact]
    public async Task GovernanceShapedDocket_IsConfirmed()
    {
        // A control transaction signed by a governance member: exempt from replay by PROVED authority
        // (pattern 23), not by its label — the confirmers resolve it against the same sealed roster.
        var control = await SignedAsync(_member, signedBy: null, sequence: 0, metadata: ("Type", "Control"));

        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, control));

        round.Achieved.Should().BeTrue(Reasons(round));
    }

    [Fact]
    public async Task GenesisDocket_BuiltByTheRealGenesisManager_IsConfirmed_AgainstTheRosterItCarries()
    {
        // Docket 0: no roster is sealed yet. The docket is built and signed by the REAL GenesisManager (with the
        // docket-signing key; the wallet double signs the no-path call with the primary key, which no roster
        // holds, so a regression to it fails here). The transaction has RegisterCreationOrchestrator's shape:
        // a ControlTransactionPayload wrapper, tx id SHA-256("genesis-{registerId}"), Metadata Type=Genesis.
        _sealedRoster = null;
        var record = new RegisterControlRecord
        {
            RegisterId = RegisterId,
            Name = "register",
            CreatedAt = DateTimeOffset.UtcNow,
            Attestations = [Attestation(_member)],
            Validators = RosterRecord().ControlRecord.Validators,
        };
        var wrapped = JsonSerializer.Serialize(
            new ControlTransactionPayload { Version = 1, Roster = record, Operation = null },
            RegisterSerializationOptions.Canonical);
        var genesisTxId = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"genesis-{RegisterId}")));
        var genesisTx = await SignedAsync(_member, signedBy: null, sequence: 0,
            payloadJson: wrapped, blueprintId: GenesisConstants.BlueprintId, txId: genesisTxId,
            actionId: "register-creation", createdAt: record.CreatedAt,
            metadata: [("Type", "Genesis"), ("RegisterName", record.Name)]);

        var docket = await _a.Genesis.CreateGenesisDocketAsync(RegisterId, [genesisTx]);
        var round = await _a.Consensus.AchieveConsensusAsync(docket);

        round.Achieved.Should().BeTrue(Reasons(round));
    }

    [Fact]
    public async Task ATransactionRefusedOnSubmission_DoesNotBurnItsSequenceNumber()
    {
        // Review finding: the replay step claimed a number for a transaction another rule refused. That
        // transaction never reaches a docket, so the confirmers never see it — and the wallet's NEXT number
        // would be a permanent gap on every one of them.
        var refused = await SignedAsync(_user, signedBy: UserAddress, sequence: 1,
            createdAt: DateTimeOffset.UtcNow.AddHours(2)); // outside the timing window

        (await _a.Engine.ValidateTransactionAsync(refused)).IsValid.Should().BeFalse();
        (await _a.Sequences.GetSequenceNumberAsync(RegisterId, UserAddress)).Should().Be(0UL);

        var genuine = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(genuine));
        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, genuine));

        round.Achieved.Should().BeTrue(Reasons(round));
    }

    [Fact]
    public async Task TwoChainedTransactionsInOneDocket_AreRefusedAlike_OnTheProposerAndTheConfirmers()
    {
        // Chain validation now runs on confirmers (they receive previous_transaction_id). A predecessor must be
        // SEALED: the second of two chained transactions fails VAL_CHAIN_001 on submission, and a proposer that
        // puts both in one docket anyway is refused by the confirmers for the same reason.
        var first = await UserTxAsync(sequence: 1);
        var second = await UserTxAsync(sequence: 2, previous: first.TransactionId);
        Accepted(await _a.Engine.ValidateTransactionAsync(first));
        (await _a.Engine.ValidateTransactionAsync(second)).Errors.Should().Contain(e => e.Code == "VAL_CHAIN_001");

        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, first, second));

        round.Achieved.Should().BeFalse();
        round.Votes.Should().OnlyContain(v => v.Decision == VoteDecision.Reject && v.RejectionReason!.Contains(second.TransactionId));
    }

    [Fact]
    public async Task AConfirmerThatMissesASealedRound_StaysBehindForThatWallet_TheDocumentedLimit()
    {
        // With the proposer counted (review R2), A + B carry a three-validator docket without C. C never saw the
        // transaction, so its node-local store stays at 0 and it refuses the wallet's next number as a gap —
        // while A + B still seal it. This pins the limit of node-local sequence stores (design §4.10); it is
        // not a fix. (Before R2 both confirmers were needed, so a missed round could not seal at all.)
        var first = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(first));

        _cDown = true;
        (await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, first))).Achieved.Should().BeTrue();
        (await _c.Sequences.GetSequenceNumberAsync(RegisterId, UserAddress)).Should().Be(0UL);

        _cDown = false;
        var second = await UserTxAsync(sequence: 2);
        Accepted(await _a.Engine.ValidateTransactionAsync(second));
        var round2 = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(6, second));

        round2.Achieved.Should().BeTrue(Reasons(round2));
        round2.Votes.Should().Contain(v => v.ValidatorId == "validator-c" && v.Decision == VoteDecision.Reject
            && v.RejectionReason!.Contains("Sequence number 2 is invalid"));
        (await _c.Sequences.GetSequenceNumberAsync(RegisterId, UserAddress)).Should().Be(0UL);
    }

    [Fact]
    public async Task TwoValidators_Seal()
    {
        // Review R2: the tally left the proposer out of the numerator but in the denominator, so a two-validator
        // network could never seal (1/2 is not > 0.51). The roster here holds A and B only.
        _peerIds = ["validator-a", "validator-b"];
        _sealedRoster = RosterOf(_a, _b);
        var tx = await UserTxAsync(sequence: 1);
        Accepted(await _a.Engine.ValidateTransactionAsync(tx));

        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, tx));

        round.Achieved.Should().BeTrue(Reasons(round));
    }

    /// <summary>A confirmer that is down: every call fails as unreachable.</summary>
    private sealed class UnreachableHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct) =>
            throw new HttpRequestException("validator-c is unreachable");
    }

    // --- the network ---

    private sealed record Keys(byte[] Public, byte[] Private);

    private sealed class Node
    {
        public required string Id { get; init; }
        public required Keys DocketKey { get; init; }
        public required ValidationEngine Engine { get; init; }
        public required WalletSequenceRepository Sequences { get; init; }
        public required ConsensusEngine Consensus { get; init; }
        public required GenesisManager Genesis { get; init; }
        public Microsoft.AspNetCore.TestHost.TestServer? Server { get; set; }
    }

    private string UserAddress => Addresses.PublicKeyToWallet(_user.Public, (byte)WalletNetworks.ED25519)!;

    private static string Endpoint(Node node) => $"http://{node.Id}";

    private async Task<Node> NodeAsync(string id)
    {
        var docketKey = await KeysAsync();
        var roster = new Mock<IGovernanceRosterService>();
        roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _sealedRoster);

        var sequences = new WalletSequenceRepository(
            _client,
            Options.Create(new ValidatorRegistryConfiguration { MongoDatabase = $"{id}-{Guid.NewGuid():N}" }),
            NullLogger<WalletSequenceRepository>.Instance);

        var register = new Mock<IRegisterServiceClient>();
        register.Setup(r => r.GetTransactionAsync(RegisterId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string txId, CancellationToken _) => _sealedOnEveryNode.GetValueOrDefault(txId));
        register.Setup(r => r.GetTransactionsByPrevTxIdAsync(
                RegisterId, It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionPage { Page = 1, PageSize = 50, Total = 0, Transactions = [] });
        register.Setup(r => r.ReadDocketAsync(RegisterId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, long number, CancellationToken _) => new DocketModel
            {
                DocketId = "previous", RegisterId = RegisterId, DocketNumber = number, DocketHash = PreviousHash,
                CreatedAt = DateTimeOffset.UtcNow, ProposerValidatorId = "validator-a", MerkleRoot = "m", Transactions = [],
            });

        var engine = new ValidationEngine(
            Options.Create(new ValidationEngineConfiguration
            {
                EnableSchemaValidation = false,
                EnableSignatureVerification = true,
                EnableChainValidation = true,
                EnableBlueprintConformance = false,
                EnableGovernanceValidation = false,
                EnableFileReferenceValidation = false,
                EnableRoutingValidation = false,
                EnableCryptoPolicyValidation = false,
                EnableParallelValidation = false,
                MaxClockSkew = TimeSpan.FromMinutes(5),
                MaxTransactionAge = TimeSpan.FromHours(1),
            }),
            new Mock<IBlueprintCache>().Object,
            new HashProvider(),
            _crypto,
            new WalletUtilities(),
            register.Object,
            new Mock<IRightsEnforcementService>().Object,
            NullLogger<ValidationEngine>.Instance,
            walletSequenceRepository: sequences,
            governanceRosterService: roster.Object,
            exemptionResolver: ExemptionAuthorityTestKit.Resolver(
                ExemptionAuthorityTestKit.AnchorFor(_genesisAnchorKey), roster.Object));

        var wallet = new Mock<IWalletServiceClient>();
        wallet.Setup(w => w.SignTransactionAsync(
                $"system-wallet-{id}", It.IsAny<byte[]>(), SorchaDerivationPaths.DocketSigning, true, It.IsAny<CancellationToken>()))
            .Returns(async (string address, byte[] digest, string? _, bool _, CancellationToken _) => new WalletSignResult
            {
                Signature = (await _crypto.SignAsync(digest, (byte)WalletNetworks.ED25519, docketKey.Private)).Value!,
                PublicKey = docketKey.Public,
                SignedBy = address,
                Algorithm = "ED25519",
            });

        var primary = await KeysAsync();
        wallet.Setup(w => w.SignDataAsync($"system-wallet-{id}", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string address, string hex, CancellationToken _) => new WalletSignResult
            {
                // The system wallet's PRIMARY key: on no roster. A docket signed with it must be refused.
                Signature = (await _crypto.SignAsync(Convert.FromHexString(hex), (byte)WalletNetworks.ED25519, primary.Private)).Value!,
                PublicKey = primary.Public,
                SignedBy = address,
                Algorithm = "ED25519",
            });

        var registry = new Mock<IValidatorRegistry>();
        registry.Setup(r => r.GetValidatorAsync(RegisterId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string validatorId, CancellationToken _) => new Sorcha.Validator.Service.Services.Interfaces.ValidatorInfo
            {
                ValidatorId = validatorId, PublicKey = $"system-wallet-{validatorId}", GrpcEndpoint = $"http://{validatorId}",
                Status = ValidatorStatus.Active, RegisteredAt = DateTimeOffset.UtcNow,
            });

        var peer = new Mock<IPeerServiceClient>();
        peer.Setup(p => p.QueryValidatorsAsync(RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(() => _peerIds
                .Select(p => new Sorcha.ServiceClients.Peer.ValidatorInfo { ValidatorId = p, GrpcEndpoint = $"http://{p}" })
                .ToList());

        var host = new Mock<IHostEnvironment>();
        host.Setup(h => h.EnvironmentName).Returns(Environments.Production);

        var consensus = new ConsensusEngine(
            peer.Object, wallet.Object, register.Object,
            new Mock<Sorcha.Validator.Core.Validators.ITransactionValidator>().Object,
            engine, registry.Object,
            Options.Create(new ConsensusConfiguration { VoteTimeout = TimeSpan.FromSeconds(30), MaxRetries = 1 }),
            Options.Create(new ValidatorConfiguration { ValidatorId = id, SystemWalletAddress = $"system-wallet-{id}" }),
            host.Object, NullLogger<ConsensusEngine>.Instance,
            _crypto, roster.Object, _hasher, _merkle);

        var systemWallet = new Mock<ISystemWalletProvider>();
        systemWallet.Setup(p => p.GetSystemWalletId()).Returns($"system-wallet-{id}");
        var genesis = new GenesisManager(
            register.Object, wallet.Object, systemWallet.Object, _merkle, _hasher,
            Options.Create(new ValidatorConfiguration { ValidatorId = id, SystemWalletAddress = $"system-wallet-{id}" }),
            NullLogger<GenesisManager>.Instance);

        return new Node
        {
            Id = id, DocketKey = docketKey, Engine = engine, Sequences = sequences, Consensus = consensus, Genesis = genesis,
        };
    }

    /// <summary>Serves a confirmer's REAL <see cref="ValidatorGrpcService"/> over in-process HTTP/2.</summary>
    private async Task HostAsync(Node node)
    {
        var builder = WebApplication.CreateSlimBuilder();
        builder.WebHost.UseTestServer();
        builder.Logging.ClearProviders();
        builder.Services.AddGrpc();
        builder.Services.AddSingleton<IConsensusEngine>(node.Consensus);
        builder.Services.AddSingleton(Options.Create(new ValidatorConfiguration { ValidatorId = node.Id, SystemWalletAddress = $"system-wallet-{node.Id}" }));
        var app = builder.Build();
        app.MapGrpcService<ValidatorGrpcService>();
        await app.StartAsync();
        node.Server = app.GetTestServer();
        _hosts.Add(app);
    }

    private AdminRoster Roster() => RosterRecord();

    private AdminRoster RosterOf(params Node[] nodes)
    {
        var roster = RosterRecord();
        roster.ControlRecord.Validators!.Validators = [.. nodes.Select(DocketSigner)];
        return roster;
    }

    private AdminRoster RosterRecord() => new()
    {
        RegisterId = RegisterId,
        ControlRecord = new RegisterControlRecord
        {
            RegisterId = RegisterId,
            Name = "register",
            CreatedAt = DateTimeOffset.UtcNow,
            Attestations = [Attestation(_member)],
            Validators = new ValidatorRoster
            {
                Validators = [DocketSigner(_a), DocketSigner(_b), DocketSigner(_c)],
                RequiredSignatures = 1,
                Version = 1,
            },
        },
    };

    private static ValidatorRosterEntry DocketSigner(Node node) => new()
    {
        ValidatorId = $"system-wallet-{node.Id}",
        PublicKey = Convert.ToBase64String(node.DocketKey.Public),
        Algorithm = SignatureAlgorithm.ED25519,
        DerivationContext = SorchaDerivationPaths.DocketSigning,
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = DateTimeOffset.UtcNow,
    };

    private static RegisterAttestation Attestation(Keys member) => new()
    {
        Role = RegisterRole.Owner,
        Subject = "did:sorcha:w:member",
        PublicKey = System.Buffers.Text.Base64Url.EncodeToString(member.Public),
        Signature = System.Buffers.Text.Base64Url.EncodeToString(new byte[64]),
        Algorithm = SignatureAlgorithm.ED25519,
        GrantedAt = DateTimeOffset.UtcNow,
    };

    // --- transactions and dockets ---

    private async Task<Keys> KeysAsync()
    {
        var set = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        return new Keys(set.PublicKey.Key!, set.PrivateKey.Key!);
    }

    /// <summary>
    /// A user action whose predecessor is already sealed on every node (chain validation finds it on each
    /// node's own Register), unless <paramref name="previous"/> names one.
    /// </summary>
    private Task<Transaction> UserTxAsync(ulong sequence, string? previous = null)
    {
        if (previous is null)
        {
            previous = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
            _sealedOnEveryNode[previous] = new TransactionModel
            {
                TxId = previous,
                RegisterId = RegisterId,
                MetaData = new TransactionMetaData { TransactionType = Sorcha.Register.Models.Enums.TransactionType.Action },
            };
        }

        return SignedAsync(_user, signedBy: UserAddress, sequence: sequence,
            previousTransactionId: previous, recipients: [UserAddress]);
    }

    private async Task<Transaction> SignedAsync(
        Keys signer,
        string? signedBy,
        ulong sequence,
        string? payloadJson = null,
        string blueprintId = "bp-1",
        string? previousTransactionId = null,
        List<string>? recipients = null,
        string? txId = null,
        string actionId = "1",
        DateTimeOffset? createdAt = null,
        params (string Key, string Value)[] metadata)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>(payloadJson ?? $$"""{"note":"{{Guid.NewGuid():N}}"}""");
        // The payload hash as the engine computes it (ValidationEngine.ValidatePayloadHash): the element
        // re-serialised with relaxed escaping — not GetRawText, which keeps the producer's escapes.
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(payload, CanonicalPayload))));
        txId ??= Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var signature = (await _crypto.SignAsync(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}")), (byte)WalletNetworks.ED25519, signer.Private)).Value!;

        return new Transaction
        {
            TransactionId = txId,
            RegisterId = RegisterId,
            BlueprintId = blueprintId,
            ActionId = actionId,
            Payload = payload,
            PayloadHash = payloadHash,
            CreatedAt = createdAt ?? DateTimeOffset.UtcNow,
            SequenceNumber = sequence,
            PreviousTransactionId = previousTransactionId,
            RecipientsWallets = recipients,
            Metadata = metadata.ToDictionary(m => m.Key, m => m.Value),
            Signatures =
            [
                new RegisterSignature
                {
                    PublicKey = signer.Public, SignatureValue = signature, Algorithm = "ED25519",
                    SignedAt = DateTimeOffset.UtcNow, SignedBy = signedBy,
                }
            ],
        };
    }

    /// <summary>A docket as the proposer (validator A) seals it: real Merkle root, hash, and signature.</summary>
    private async Task<Docket> DocketAsync(long number, params Transaction[] transactions)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var previous = number > 0 ? PreviousHash : null;
        var merkleRoot = _merkle.ComputeMerkleRoot(transactions
            .Select(t => _hasher.ComputeTransactionHash(t.TransactionId, t.PayloadHash, t.CreatedAt)).ToList());
        var hash = _hasher.ComputeDocketHash(RegisterId, number, previous, merkleRoot, createdAt);
        var signature = (await _crypto.SignAsync(
            Convert.FromHexString(hash), (byte)WalletNetworks.ED25519, _a.DocketKey.Private)).Value!;

        return new Docket
        {
            DocketId = hash,
            RegisterId = RegisterId,
            DocketNumber = number,
            PreviousHash = previous,
            DocketHash = hash,
            CreatedAt = createdAt,
            Transactions = [.. transactions],
            Status = DocketStatus.Proposed,
            ProposerValidatorId = _a.Id,
            ProposerSignature = new RegisterSignature
            {
                PublicKey = _a.DocketKey.Public, SignatureValue = signature, Algorithm = "ED25519", SignedAt = createdAt,
            },
            MerkleRoot = merkleRoot,
        };
    }

    private static void Accepted(ValidationEngineResult result) =>
        result.IsValid.Should().BeTrue("the proposer validates on submission: "
            + string.Join("; ", result.Errors.Select(e => $"{e.Code} {e.Message}")));

    private static string Reasons(ConsensusResult result) =>
        $"{result.FailureReason}; votes: " + string.Join(" | ",
            result.Votes.Select(v => $"{v.ValidatorId}={v.Decision} {v.RejectionReason}"));
}
