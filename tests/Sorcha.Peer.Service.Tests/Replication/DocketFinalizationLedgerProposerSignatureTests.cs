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

namespace Sorcha.Peer.Service.Tests.Replication;

/// <summary>
/// SEC-016 PR 10. Once the ledger persists <see cref="DocketHeader.ProposerSignature"/>, the Peer's
/// cached docket (a serialised <see cref="DocketModel"/>) carries it in the LEDGER shape
/// (<see cref="LedgerSignature"/>: <c>signature</c>, base64url). Before PR 10 the proposer check
/// always skipped, because no docket carried one. It must keep accepting what it accepted (the check is
/// NOT switched on by this PR — the genesis docket is signed with the system wallet's primary key,
/// not the roster's docket-signing key, so enforcing it would refuse every replicated genesis docket;
/// that moves to SEC-016 PR 11), and it must carry the signature onto the replica. A master-era Peer
/// demanded <c>SignatureValue</c> and would have refused this shape outright.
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
    public async Task LedgerShapedProposerSignature_IsAcceptedAndCarriedToTheReplica(WalletNetworks network)
    {
        var (docket, _) = await SignedDocketAsync("reg-ledger-ok", network, tamper: false);

        var record = await _service.FinalizeAsync("reg-ledger-ok", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        _registerClient.Verify(c => c.WriteDocketAsync(
            It.Is<DocketModel>(d => d.ReplicatedFromPeer && d.ProposerSignature != null
                && d.ProposerSignature.Algorithm == AlgorithmMapper.ToAlgorithmName(network)
                && d.ProposerSignature.Signature.Length > 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LedgerShapedProposerSignature_IsNotYetEnforced_SoAKeyOutsideTheRosterIsNotRefused()
    {
        // Pins the deferral. The genesis docket really is signed by a key the roster does not hold
        // (the system wallet's primary key), so switching enforcement on here would stop replication.
        // When PR 11 enforces it, this test is expected to change — deliberately, with the genesis
        // signer fixed in the same PR.
        var (docket, _) = await SignedDocketAsync("reg-ledger-deferred", WalletNetworks.ED25519, tamper: true);

        var record = await _service.FinalizeAsync("reg-ledger-deferred", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
    }

    [Fact]
    public async Task CachedLedgerShapedGenesisDocket_IsNotTakenAsTheRoster()
    {
        // The roster fallback (ValidatorKeyCache.ExtractFromGenesisDocket) reads docket 0's
        // ProposerSignature. With the genesis docket cached, no control transaction, and the ledger
        // shape present, it must neither throw nor cache docket 0's signer (the system wallet's PRIMARY
        // key) as the roster: the next docket is then refused for want of a roster, as it was when
        // docket 0 carried no proposer signature at all.
        var (genesis, _) = await SignedDocketAsync("reg-genesis-cached", WalletNetworks.ED25519, tamper: false);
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
        var (docket, _) = await SignedDocketAsync("reg-legacy", WalletNetworks.ED25519, tamper: false, omitSignature: true);

        var record = await _service.FinalizeAsync("reg-legacy", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        _registerClient.Verify(c => c.WriteDocketAsync(
            It.Is<DocketModel>(d => d.ProposerSignature == null), It.IsAny<CancellationToken>()), Times.Once);
    }

    private async Task<(CachedDocket Docket, DocketModel Model)> SignedDocketAsync(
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
        }, model);
    }
}
