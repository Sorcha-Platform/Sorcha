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
/// (<see cref="LedgerSignature"/>: <c>Signature</c>, base64url). The proposer check used to skip when
/// the element was absent; now it is present, so it must read this shape — otherwise every replicated
/// docket would be reported "incomplete" and refused. These run the REAL
/// <see cref="DocketFinalizationService"/> and the REAL <see cref="CryptoModule"/>.
/// </summary>
public class DocketFinalizationLedgerProposerSignatureTests
{
    private readonly Mock<IRegisterServiceClient> _registerClient = new();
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
            new ValidatorKeyCache(new Mock<ILogger<ValidatorKeyCache>>().Object),
            new RegisterCache(new Mock<ILogger<RegisterCache>>().Object),
            _crypto,
            new DocketHasher(new HashProvider()));
    }

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task LedgerShapedProposerSignature_RealSignature_IsVerifiedAndCarriedToTheReplica(WalletNetworks network)
    {
        var (docket, _) = await SignedDocketAsync("reg-ledger-ok", network, tamper: false);

        var record = await _service.FinalizeAsync("reg-ledger-ok", docket);

        record.Status.Should().Be(FinalizationStatus.Finalized, record.ErrorMessage);
        _registerClient.Verify(c => c.WriteDocketAsync(
            It.Is<DocketModel>(d => d.ProposerSignature != null
                && d.ProposerSignature.Algorithm == AlgorithmMapper.ToAlgorithmName(network)
                && d.ProposerSignature.Signature.Length > 0),
            It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task LedgerShapedProposerSignature_Tampered_IsRefused()
    {
        var (docket, _) = await SignedDocketAsync("reg-ledger-bad", WalletNetworks.ED25519, tamper: true);

        var record = await _service.FinalizeAsync("reg-ledger-bad", docket);

        record.Status.Should().Be(FinalizationStatus.Rejected);
        _registerClient.Verify(
            c => c.WriteDocketAsync(It.IsAny<DocketModel>(), It.IsAny<CancellationToken>()), Times.Never);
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
