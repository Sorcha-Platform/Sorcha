// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Peer.Service.Models;
using Sorcha.Peer.Service.Replication;
using Sorcha.Peer.Service.Tests.Replication;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Constants;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;
using ValidatorTransaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Cli.ContractTests;

/// <summary>
/// SEC-016 PR 11d — the blocking honest-path seam. The REAL <see cref="DocketBuilder"/> builds docket 0 (through the
/// REAL <see cref="GenesisManager"/>) and docket 1, with a genesis transaction in the shape
/// <c>RegisterCreationOrchestrator</c> emits. Each docket is projected by the REAL <c>DocketRegisterProjection</c>
/// (what the owning Register stores and a peer serves), delivered to the Peer's cache in the wire shape, and
/// finalized by the REAL replication gate (<see cref="DocketFinalizationService"/>). No synthetic genesis: if the
/// gate and the producer disagree about any byte the gate checks, this fails.
/// </summary>
public sealed class ReplicationGateHonestPathContractTests
{
    private static readonly JsonSerializerOptions Relaxed = new()
    {
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _hasher = new(new HashProvider());
    private readonly MerkleTree _merkle = new(new HashProvider());

    [Fact]
    public async Task RealGenesisAndRealDocket_FromTheRealProducers_PassTheReplicationGate()
    {
        var chain = new ReplicatedChain(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16)));
        var registerId = chain.RegisterId;
        var docketKey = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var primaryKey = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;

        // The validator's wallet: the docket-signing purpose key for the docket-signing context, the PRIMARY key for
        // a no-path call (which no roster holds — a regression to it must fail this test).
        var wallet = new Mock<IWalletServiceClient>();
        wallet.Setup(w => w.SignTransactionAsync("system-wallet", It.IsAny<byte[]>(), SorchaDerivationPaths.DocketSigning, true, It.IsAny<CancellationToken>()))
            .Returns(async (string a, byte[] d, string? _, bool _, CancellationToken _) => new WalletSignResult
            {
                Signature = (await _crypto.SignAsync(d, (byte)WalletNetworks.ED25519, docketKey.PrivateKey.Key!)).Value!,
                PublicKey = docketKey.PublicKey.Key!, SignedBy = a, Algorithm = "ED25519",
            });
        wallet.Setup(w => w.SignDataAsync("system-wallet", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string a, string hex, CancellationToken _) => new WalletSignResult
            {
                Signature = (await _crypto.SignAsync(Convert.FromHexString(hex), (byte)WalletNetworks.ED25519, primaryKey.PrivateKey.Key!)).Value!,
                PublicKey = primaryKey.PublicKey.Key!, SignedBy = a, Algorithm = "ED25519",
            });

        // The owning validator's view of its own Register: empty, then holding docket 0.
        var height = 0L;
        DocketModel? latest = null;
        var ownerRegister = new Mock<IRegisterServiceClient>();
        ownerRegister.Setup(r => r.GetRegisterHeightAsync(registerId, It.IsAny<CancellationToken>())).ReturnsAsync(() => height);
        ownerRegister.Setup(r => r.ReadLatestDocketAsync(registerId, It.IsAny<CancellationToken>())).ReturnsAsync(() => latest);

        var systemWallet = new Mock<ISystemWalletProvider>();
        systemWallet.Setup(s => s.GetSystemWalletId()).Returns("system-wallet");
        var config = Options.Create(new ValidatorConfiguration { ValidatorId = "validator-1", SystemWalletAddress = "system-wallet" });
        var genesisManager = new GenesisManager(ownerRegister.Object, wallet.Object, systemWallet.Object, _merkle, _hasher,
            config, NullLogger<GenesisManager>.Instance);
        var queue = new InMemoryVerifiedTransactionQueue(Options.Create(new VerifiedQueueConfiguration()),
            NullLogger<InMemoryVerifiedTransactionQueue>.Instance);
        var builder = new DocketBuilder(queue, ownerRegister.Object, wallet.Object, genesisManager, _merkle, _hasher,
            config, Options.Create(new DocketBuildConfiguration()), NullLogger<DocketBuilder>.Instance);

        // Docket 0: the genesis transaction as RegisterCreationOrchestrator.CreateGenesisTransaction builds it.
        var control = new RegisterControlRecord
        {
            RegisterId = registerId,
            Name = "register",
            CreatedAt = DateTimeOffset.UtcNow,
            Attestations = [],
            Validators = new ValidatorRoster
            {
                Validators =
                [
                    new ValidatorRosterEntry
                    {
                        ValidatorId = "system-wallet", PublicKey = Convert.ToBase64String(docketKey.PublicKey.Key!),
                        Algorithm = SignatureAlgorithm.ED25519, DerivationContext = SorchaDerivationPaths.DocketSigning,
                        Status = ValidatorKeyStatus.Active, AuthorizedAt = DateTimeOffset.UtcNow,
                    }
                ],
                RequiredSignatures = 1,
                Version = 1,
            },
        };
        var wrapped = JsonSerializer.Serialize(new ControlTransactionPayload { Version = 1, Roster = control, Operation = null },
            RegisterSerializationOptions.Canonical);
        var genesisTx = Tx(
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"genesis-{registerId}"))),
            registerId, wrapped, GenesisConstants.BlueprintId, "register-creation",
            new() { ["Type"] = "Genesis", ["RegisterName"] = control.Name, ["SystemWalletAddress"] = "system-wallet" });
        queue.Enqueue(registerId, genesisTx);

        var docket0 = await builder.BuildDocketAsync(registerId, forceBuild: true);
        docket0.Should().NotBeNull();
        docket0!.DocketNumber.Should().Be(0);

        (await FinalizeAsync(chain, docket0)).Status.Should().Be(FinalizationStatus.Finalized, "the real genesis docket replicates");

        // Docket 1: an ordinary action, built by the real DocketBuilder on top of docket 0.
        height = 1;
        latest = chain.Register.Dockets[0];
        queue.Enqueue(registerId, Tx(Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(32)), registerId,
            """{"applicant":"Ada","amount":12}""", "bp-1", "1", new() { ["Type"] = "Action" }));

        var docket1 = await builder.BuildDocketAsync(registerId, forceBuild: true);
        docket1.Should().NotBeNull();
        docket1!.DocketNumber.Should().Be(1);

        var record = await FinalizeAsync(chain, docket1);
        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
    }

    /// <summary>
    /// What a Peer receives for a docket the owner sealed: the projection's <see cref="DocketModel"/> serialised as
    /// <c>CachedDocket.Data</c>, and each stored transaction as canonical JSON in the transaction cache.
    /// </summary>
    private static async Task<DocketFinalizationRecord> FinalizeAsync(ReplicatedChain chain, Sorcha.Validator.Service.Models.Docket docket)
    {
        var model = DocketRegisterProjection.ToDocketModel(docket);
        var entry = chain.Cache.GetOrCreate(chain.RegisterId);
        foreach (var tx in model.Transactions)
        {
            entry.AddOrUpdateTransaction(new CachedTransaction
            {
                TransactionId = tx.TxId,
                RegisterId = chain.RegisterId,
                Data = JsonSerializer.SerializeToUtf8Bytes(tx, RegisterSerializationOptions.Canonical),
            });
        }

        var cached = new CachedDocket
        {
            RegisterId = chain.RegisterId,
            Version = model.DocketNumber,
            Data = JsonSerializer.SerializeToUtf8Bytes(model),
            DocketHash = model.DocketHash,
            PreviousHash = model.PreviousHash,
            TransactionIds = model.Transactions.Select(t => t.TxId).ToList(),
            CreatedAt = model.CreatedAt,
        };
        entry.AddOrUpdateDocket(cached);
        return await chain.Service.FinalizeAsync(chain.RegisterId, cached);
    }

    private static ValidatorTransaction Tx(
        string txId, string registerId, string payloadJson, string blueprintId, string actionId, Dictionary<string, string> metadata)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>(payloadJson);
        return new ValidatorTransaction
        {
            TransactionId = txId,
            RegisterId = registerId,
            BlueprintId = blueprintId,
            ActionId = actionId,
            Payload = payload,
            PayloadHash = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload, Relaxed)))),
            CreatedAt = DateTimeOffset.UtcNow,
            Metadata = metadata,
            Signatures =
            [
                new RegisterSignature { PublicKey = new byte[32], SignatureValue = new byte[64], Algorithm = "ED25519", SignedAt = DateTimeOffset.UtcNow }
            ],
        };
    }
}
