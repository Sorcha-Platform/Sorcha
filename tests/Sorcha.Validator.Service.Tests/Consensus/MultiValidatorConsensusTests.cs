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
            HttpHandler = (endpoint == Endpoint(_b) ? _b : _c).Server!.CreateHandler(),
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
        (await _a.Engine.ValidateTransactionAsync(first)).IsValid.Should().BeTrue("the proposer validates on submission");

        var round1 = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(5, first));

        round1.Achieved.Should().BeTrue(Reasons(round1));
        round1.Votes.Should().HaveCount(2).And.OnlyContain(v => v.Decision == VoteDecision.Approve);

        var second = await UserTxAsync(sequence: 2);
        (await _a.Engine.ValidateTransactionAsync(second)).IsValid.Should().BeTrue();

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
        (await _a.Engine.ValidateTransactionAsync(tx)).IsValid.Should().BeTrue();
        var docket = await DocketAsync(5, tx);

        (await _a.Consensus.AchieveConsensusAsync(docket)).Achieved.Should().BeTrue();
        var again = await _a.Consensus.AchieveConsensusAsync(docket);

        again.Achieved.Should().BeTrue(Reasons(again));
    }

    [Fact]
    public async Task ADifferentTransactionReusingASequenceNumber_IsRefusedByTheConfirmers()
    {
        var original = await UserTxAsync(sequence: 1);
        (await _a.Engine.ValidateTransactionAsync(original)).IsValid.Should().BeTrue();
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
    public async Task GenesisShapedDocket_IsConfirmed_AgainstTheRosterItCarries()
    {
        // Docket 0: no roster is sealed yet. The confirmers judge the proposer against the roster in the
        // docket's own control transaction, and the register-genesis exemption is granted because no roster
        // exists (the transaction that CREATES it).
        _sealedRoster = null;
        var record = new RegisterControlRecord
        {
            RegisterId = RegisterId,
            Name = "register",
            CreatedAt = DateTimeOffset.UtcNow,
            Attestations = [Attestation(_member)],
            Validators = RosterRecord().ControlRecord.Validators,
        };
        var genesis = await SignedAsync(_member, signedBy: null, sequence: 0,
            payloadJson: JsonSerializer.Serialize(record), blueprintId: GenesisConstants.BlueprintId);

        var round = await _a.Consensus.AchieveConsensusAsync(await DocketAsync(0, genesis));

        round.Achieved.Should().BeTrue(Reasons(round));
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

        var engine = new ValidationEngine(
            Options.Create(new ValidationEngineConfiguration
            {
                EnableSchemaValidation = false,
                EnableSignatureVerification = true,
                EnableChainValidation = false,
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
            new Mock<IRegisterServiceClient>().Object,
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

        var register = new Mock<IRegisterServiceClient>();
        register.Setup(r => r.ReadDocketAsync(RegisterId, It.IsAny<long>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, long number, CancellationToken _) => new DocketModel
            {
                DocketId = "previous", RegisterId = RegisterId, DocketNumber = number, DocketHash = PreviousHash,
                CreatedAt = DateTimeOffset.UtcNow, ProposerValidatorId = "validator-a", MerkleRoot = "m", Transactions = [],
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
            .ReturnsAsync(() =>
            [
                new Sorcha.ServiceClients.Peer.ValidatorInfo { ValidatorId = "validator-a", GrpcEndpoint = "http://validator-a" },
                new Sorcha.ServiceClients.Peer.ValidatorInfo { ValidatorId = "validator-b", GrpcEndpoint = "http://validator-b" },
                new Sorcha.ServiceClients.Peer.ValidatorInfo { ValidatorId = "validator-c", GrpcEndpoint = "http://validator-c" },
            ]);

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

        return new Node { Id = id, DocketKey = docketKey, Engine = engine, Sequences = sequences, Consensus = consensus };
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

    private Task<Transaction> UserTxAsync(ulong sequence) =>
        SignedAsync(_user, signedBy: UserAddress, sequence: sequence,
            previousTransactionId: Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)),
            recipients: [UserAddress]);

    private async Task<Transaction> SignedAsync(
        Keys signer,
        string? signedBy,
        ulong sequence,
        string? payloadJson = null,
        string blueprintId = "bp-1",
        string? previousTransactionId = null,
        List<string>? recipients = null,
        params (string Key, string Value)[] metadata)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>(payloadJson ?? $$"""{"note":"{{Guid.NewGuid():N}}"}""");
        // The payload hash as the engine computes it (ValidationEngine.ValidatePayloadHash): the element
        // re-serialised with relaxed escaping — not GetRawText, which keeps the producer's escapes.
        var payloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(
            JsonSerializer.Serialize(payload, CanonicalPayload))));
        var txId = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32));
        var signature = (await _crypto.SignAsync(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}")), (byte)WalletNetworks.ED25519, signer.Private)).Value!;

        return new Transaction
        {
            TransactionId = txId,
            RegisterId = RegisterId,
            BlueprintId = blueprintId,
            ActionId = "1",
            Payload = payload,
            PayloadHash = payloadHash,
            CreatedAt = DateTimeOffset.UtcNow,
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

    private static string Reasons(ConsensusResult result) =>
        $"{result.FailureReason}; votes: " + string.Join(" | ",
            result.Votes.Select(v => $"{v.ValidatorId}={v.Decision} {v.RejectionReason}"));
}
