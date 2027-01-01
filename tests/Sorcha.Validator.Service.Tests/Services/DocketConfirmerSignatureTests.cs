// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Models;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11a: <see cref="DocketConfirmer"/> verifies the initiator's signature with the same local,
/// roster-checked rule as <see cref="ConsensusEngine"/>, and signs the raw 32-byte docket digest. It used to
/// pass <c>UTF8.GetBytes(hex hash)</c> (64 bytes) to methods that require 32 and throw, so it could neither
/// verify nor sign anything. Real <see cref="CryptoModule"/>, real hasher and Merkle tree.
/// </summary>
public class DocketConfirmerSignatureTests
{
    private const string RegisterId = "0123456789abcdef0123456789abcdef";

    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _hasher = new(new HashProvider());
    private readonly MerkleTree _merkle = new(new HashProvider());
    private readonly Mock<IWalletIntegrationService> _wallet = new();
    private readonly Mock<IGovernanceRosterService> _roster = new();

    [Fact]
    public async Task InitiatorSignedWithARosterKey_IsConfirmed_AndTheConfirmerSignsTheRawDigest()
    {
        var proposer = await KeysAsync();
        SealedRoster(proposer);
        var docket = await DocketAsync(proposer);
        byte[]? signed = null;
        _wallet.Setup(w => w.SignDocketAsync(It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Callback((byte[] hash, CancellationToken _) => signed = hash)
            .ReturnsAsync(new RegisterSignature { PublicKey = [1], SignatureValue = [2], Algorithm = "ED25519", SignedAt = DateTimeOffset.UtcNow });

        var result = await Confirmer().ConfirmDocketAsync(docket, docket.ProposerSignature, term: 1);

        result.Confirmed.Should().BeTrue(result.RejectionDetails);
        signed.Should().Equal(Convert.FromHexString(docket.DocketHash));
    }

    [Fact]
    public async Task InitiatorSignedWithAKeyNotOnTheRoster_IsRejected()
    {
        var proposer = await KeysAsync();
        SealedRoster(await KeysAsync());
        var docket = await DocketAsync(proposer);

        var result = await Confirmer().ConfirmDocketAsync(docket, docket.ProposerSignature, term: 1);

        result.Confirmed.Should().BeFalse();
        result.RejectionReason.Should().Be(DocketRejectionReason.InvalidInitiatorSignature);
    }

    private DocketConfirmer Confirmer()
    {
        var validation = new Mock<IValidationEngine>();
        validation.Setup(v => v.ValidateTransactionAsync(It.IsAny<Transaction>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Transaction tx, CancellationToken _) => ValidationEngineResult.Success(tx.TransactionId, tx.RegisterId, TimeSpan.Zero));
        var registry = new Mock<IValidatorRegistry>();
        registry.Setup(r => r.IsRegisteredAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);
        var election = new Mock<ILeaderElectionService>();
        election.Setup(e => e.CurrentTerm).Returns(1);
        election.Setup(e => e.GetLeaderForTerm(It.IsAny<long>())).Returns("validator-a");

        return new DocketConfirmer(
            Options.Create(new DocketConfirmerConfiguration
            {
                VerifyInitiatorSignature = true, VerifyDocketHash = true, VerifyMerkleRoot = true,
                EnableParallelValidation = false, ValidationTimeout = TimeSpan.FromSeconds(30),
                MaxClockSkew = TimeSpan.FromMinutes(5), MaxDocketAge = TimeSpan.FromMinutes(10),
            }),
            validation.Object, _wallet.Object, registry.Object, election.Object,
            new Mock<IBadActorDetector>().Object, _merkle, _hasher,
            new Mock<ILogger<DocketConfirmer>>().Object, _crypto, _roster.Object);
    }

    private sealed record Keys(byte[] Public, byte[] Private);

    private async Task<Keys> KeysAsync()
    {
        var set = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        return new Keys(set.PublicKey.Key!, set.PrivateKey.Key!);
    }

    private void SealedRoster(Keys keys) =>
        _roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdminRoster
            {
                RegisterId = RegisterId,
                ControlRecord = new RegisterControlRecord
                {
                    Validators = new ValidatorRoster
                    {
                        Validators =
                        [
                            new ValidatorRosterEntry
                            {
                                ValidatorId = "ws1-node", PublicKey = Convert.ToBase64String(keys.Public),
                                Algorithm = SignatureAlgorithm.ED25519, DerivationContext = SorchaDerivationPaths.DocketSigning,
                                Status = ValidatorKeyStatus.Active, AuthorizedAt = DateTimeOffset.UtcNow,
                            }
                        ],
                    },
                },
            });

    private async Task<Docket> DocketAsync(Keys proposer)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var transactions = new List<Transaction>
        {
            new()
            {
                TransactionId = "tx-1", RegisterId = RegisterId, BlueprintId = "bp", ActionId = "1",
                Payload = JsonDocument.Parse("""{"a":1}""").RootElement, PayloadHash = "ph", CreatedAt = createdAt,
                Signatures = [new RegisterSignature { PublicKey = [1], SignatureValue = [2], Algorithm = "ED25519", SignedBy = "ws1x", SignedAt = createdAt }],
            }
        };
        var previousHash = new string('a', 64);
        var merkleRoot = _merkle.ComputeMerkleRoot(
            transactions.Select(t => _hasher.ComputeTransactionHash(t.TransactionId, t.PayloadHash, t.CreatedAt)).ToList());
        var hash = _hasher.ComputeDocketHash(RegisterId, 5, previousHash, merkleRoot, createdAt);
        var signature = (await _crypto.SignAsync(Convert.FromHexString(hash), (byte)WalletNetworks.ED25519, proposer.Private)).Value!;

        return new Docket
        {
            DocketId = hash, RegisterId = RegisterId, DocketNumber = 5, PreviousHash = previousHash, DocketHash = hash,
            CreatedAt = createdAt, Transactions = transactions, Status = DocketStatus.Proposed,
            ProposerValidatorId = "validator-a", MerkleRoot = merkleRoot,
            ProposerSignature = new RegisterSignature
            {
                PublicKey = proposer.Public, SignatureValue = signature, Algorithm = "ED25519", SignedAt = createdAt,
            },
        };
    }
}
