// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Peer;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Validator.Core.Validators;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Sorcha.Wallet.Contracts.Constants;
using Xunit;
using ConsensusVote = Sorcha.Register.Models.ConsensusVote;
using VoteDecision = Sorcha.Register.Models.VoteDecision;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11a: <see cref="ConsensusEngine"/> verifies the proposer and every vote locally against the
/// register's roster (design §4.4–4.6, research F8), recomputes the docket's hash and Merkle root, and no
/// longer approves on a structural fallback. Real <see cref="CryptoModule"/>, real hasher and Merkle tree.
/// </summary>
public class ConsensusEngineLocalVerificationTests
{
    private const string RegisterId = "0123456789abcdef0123456789abcdef";

    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _hasher = new(new HashProvider());
    private readonly MerkleTree _merkle = new(new HashProvider());
    private readonly Mock<IGovernanceRosterService> _roster = new();
    private readonly Mock<IRegisterServiceClient> _register = new();
    private readonly Mock<IValidationEngine> _validation = new();
    private readonly Mock<ITransactionValidator> _structural = new();
    private readonly Mock<IWalletServiceClient> _wallet = new();
    private readonly Mock<IValidatorRegistry> _registry = new();
    private readonly Mock<IPeerServiceClient> _peer = new();

    public ConsensusEngineLocalVerificationTests()
    {
        _validation
            .Setup(v => v.ValidateTransactionAsync(It.IsAny<Transaction>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Transaction tx, CancellationToken _) =>
                ValidationEngineResult.Success(tx.TransactionId, tx.RegisterId, TimeSpan.Zero));
        _wallet
            .Setup(w => w.CreateOrRetrieveSystemWalletAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync("system-wallet");
        _wallet
            .Setup(w => w.SignDataAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult { Signature = [1], PublicKey = [2], SignedBy = "w", Algorithm = "ED25519" });
        _wallet
            .Setup(w => w.SignTransactionAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult { Signature = [1], PublicKey = [2], SignedBy = "w", Algorithm = "ED25519" });
        _registry
            .Setup(r => r.GetValidatorAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string id, CancellationToken _) => new Sorcha.Validator.Service.Services.Interfaces.ValidatorInfo
            {
                ValidatorId = id,
                PublicKey = "system-wallet-address",
                GrpcEndpoint = "http://x",
                Status = Sorcha.Validator.Service.Services.Interfaces.ValidatorStatus.Active,
                RegisteredAt = DateTimeOffset.UtcNow,
            });
    }

    [Fact]
    public async Task ProposerSignedWithItsRosterDocketSigningKey_IsApproved()
    {
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Approve, vote.RejectionReason);
    }

    [Fact]
    public async Task ProposerSignedWithItsBlueprintPublishKey_IsRejected()
    {
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer, SorchaDerivationPaths.BlueprintPublish), Entry(await KeysAsync()));
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Invalid proposer signature").And.Contain("not an active");
    }

    [Fact]
    public async Task ProposerAlgorithmDisagreesWithTheRoster_IsRejected()
    {
        var proposer = await KeysAsync();
        var mislabelled = Entry(proposer);
        mislabelled.Algorithm = SignatureAlgorithm.NISTP256;
        SealedRoster(mislabelled);
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("roster records this key as NISTP256");
    }

    [Fact]
    public async Task TransactionsChangedAfterSigning_AreRejectedOnTheMerkleRoot()
    {
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);
        docket.Transactions.Add(Transaction("tx-smuggled", docket.CreatedAt));

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Merkle root");
    }

    [Fact]
    public async Task HeaderChangedAfterSigning_IsRejectedOnTheDocketHash()
    {
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var signed = await DocketAsync(proposer, 5);
        var docket = Clone(signed, createdAt: signed.CreatedAt.AddSeconds(1));
        PreviousDocketExists(docket);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Docket hash");
    }

    [Fact]
    public async Task ValidationEngineThrows_IsRejected_NotApprovedOnAStructuralFallback()
    {
        // Encodes NEW behaviour: the engine used to catch the exception and approve on
        // TransactionValidator.ValidateTransactionStructure alone (fail open, and node-dependent).
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);
        _validation
            .Setup(v => v.ValidateTransactionAsync(It.IsAny<Transaction>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("blueprint cache unavailable"));
        _structural
            .Setup(s => s.ValidateTransactionStructure(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<JsonElement>(), It.IsAny<string>(), It.IsAny<List<TransactionSignature>>(), It.IsAny<DateTimeOffset>()))
            .Returns(Sorcha.Validator.Core.Models.ValidationResult.Success());

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        _structural.Verify(s => s.ValidateTransactionStructure(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
            It.IsAny<JsonElement>(), It.IsAny<string>(), It.IsAny<List<TransactionSignature>>(), It.IsAny<DateTimeOffset>()),
            Times.Never);
    }

    [Fact]
    public async Task GenesisDocket_IsJudgedAgainstItsOwnControlRoster()
    {
        var proposer = await KeysAsync();
        _roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AdminRoster?)null);
        var docket = await DocketAsync(proposer, 0, genesisRoster: [Entry(proposer)]);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Approve, vote.RejectionReason);
    }

    [Fact]
    public async Task SecondGenesis_OnARegisterThatAlreadyHasASealedRoster_IsRejected()
    {
        // A docket 0 that brings its own roster would let its proposer choose who judges it — even a proposer
        // the sealed roster lists. Once a roster is sealed, a docket 0 is refused outright.
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 0, genesisRoster: [Entry(proposer)]);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Invalid proposer signature");
    }

    [Fact]
    public async Task GenesisDocketWithoutAControlRoster_IsRejected()
    {
        var proposer = await KeysAsync();
        _roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AdminRoster?)null);
        var docket = await DocketAsync(proposer, 0);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Invalid proposer signature");
    }

    [Fact]
    public async Task NonGenesisDocketWithNoSealedRoster_IsRejected()
    {
        var proposer = await KeysAsync();
        _roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((AdminRoster?)null);
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);

        var vote = await Engine().ValidateAndVoteAsync(docket);

        vote.Decision.Should().Be(VoteDecision.Reject);
    }

    // --- votes ---

    [Fact]
    public async Task VoteByARosterDocketSigningKey_IsCounted()
    {
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync([await VoteAsync(voter, docket, "validator-b")], docket, default);

        valid.Should().ContainSingle();
    }

    [Fact]
    public async Task VoteByAKeyNotOnTheRoster_IsDropped()
    {
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync([await VoteAsync(voter, docket, "validator-b")], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task OneKeyVotingUnderTwoValidatorIds_IsCountedOnce()
    {
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync(
            [await VoteAsync(voter, docket, "validator-b"), await VoteAsync(voter, docket, "validator-c")], docket, default);

        valid.Should().ContainSingle();
    }

    [Fact]
    public async Task VoteNamingAnotherDocketHash_IsDropped()
    {
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);
        var elsewhere = await VoteAsync(voter, docket, "validator-b", docketHash: new string('0', 64));

        var valid = await Engine().ValidateVotesAsync([elsewhere], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task VoteSignedOverTheBareDocketHash_IsDropped()
    {
        // SEC-016 PR 11b: a vote over the bare docket hash is the same bytes a proposer signs — with votes on the
        // proposer's key, it would let a relay pass a vote off as a ProposerSignature. Votes sign VoteDigest.
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync(
            [await VoteAsync(voter, docket, "validator-b", legacyDigest: true)], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task P7_AByzantineVoteClaimingAnotherValidatorsId_DoesNotDisplaceItsGenuineVote()
    {
        // Review P7: B signs with ITS OWN key but claims "validator-c". Dedupe was on the claimed id, so C's
        // genuine vote was then dropped as a "double vote" and C was reported for it.
        var proposer = await KeysAsync();
        var b = await KeysAsync();
        var c = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(b), Entry(c));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync(
            [await VoteAsync(b, docket, "validator-c"), await VoteAsync(c, docket, "validator-c")], docket, default);

        valid.Select(v => v.ValidatorSignature.PublicKey).Should().BeEquivalentTo([b.Public, c.Public]);
        _peer.Verify(p => p.ReportValidatorBehaviorAsync("validator-c", "DoubleVote", It.IsAny<string>(),
            It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task R3_AVoteSignedByTheProposersOwnKey_IsNotCounted()
    {
        // The proposer's signature is already on the docket; a "vote" by the same key is not a second approval.
        var proposer = await KeysAsync();
        var b = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(b));
        var docket = await DocketAsync(proposer, 5);

        var valid = await Engine().ValidateVotesAsync([await VoteAsync(proposer, docket, "validator-b")], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task RejectionRelabelledAsAnApproval_IsDropped()
    {
        // The decision is signed: a reject vote cannot be presented as an approve.
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);

        var relabelled = await VoteAsync(voter, docket, "validator-b", signedApproval: false);

        var valid = await Engine().ValidateVotesAsync([relabelled], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task VoteClaimingAnotherValidatorId_IsDropped()
    {
        // The claimed id is signed too: a vote signed as "validator-b" cannot be counted as "validator-c".
        var proposer = await KeysAsync();
        var voter = await KeysAsync();
        SealedRoster(Entry(proposer), Entry(voter));
        var docket = await DocketAsync(proposer, 5);
        var signedAsB = await VoteAsync(voter, docket, "validator-b");
        var claimedAsC = new ConsensusVote
        {
            VoteId = signedAsB.VoteId, DocketId = signedAsB.DocketId, ValidatorId = "validator-c",
            Decision = signedAsB.Decision, VotedAt = signedAsB.VotedAt, DocketHash = signedAsB.DocketHash,
            ValidatorSignature = signedAsB.ValidatorSignature,
        };

        var valid = await Engine().ValidateVotesAsync([claimedAsC], docket, default);

        valid.Should().BeEmpty();
    }

    [Fact]
    public async Task OwnVote_IsSignedWithTheDocketSigningKey_OverTheVoteDigest()
    {
        var proposer = await KeysAsync();
        SealedRoster(Entry(proposer));
        var docket = await DocketAsync(proposer, 5);
        PreviousDocketExists(docket);

        await Engine().ValidateAndVoteAsync(docket);

        var expected = VoteSigningHelper.VoteDigest(docket.RegisterId, docket.DocketHash, true, "validator-self");
        _wallet.Verify(w => w.SignTransactionAsync(
            "system-wallet", It.Is<byte[]>(d => d.SequenceEqual(expected)),
            SorchaDerivationPaths.DocketSigning, true, It.IsAny<CancellationToken>()), Times.Once);
        _wallet.Verify(w => w.SignDataAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(1, true, 2, true)]   // R2: two validators — the proposer plus one confirmer — now seal
    [InlineData(0, true, 2, false)]  // the proposer alone is half, not more than half
    [InlineData(1, true, 3, true)]   // three validators: proposer + one confirmer is 2/3
    [InlineData(0, true, 3, false)]
    [InlineData(1, false, 2, false)] // an unverified proposer signature is not an approval
    [InlineData(5, true, 0, false)]  // no roster: nothing to judge against
    public void R2_TheProposerCounts_AndTheDenominatorIsTheRoster(int confirmers, bool proposerSigned, int roster, bool achieved)
    {
        ConsensusEngine.Tally(confirmers, proposerSigned, roster, threshold: 0.51).Achieved.Should().Be(achieved);
    }

    [Fact]
    public void R2_ExactlyTheThreshold_IsNotAMajority() =>
        ConsensusEngine.Tally(0, proposerSigned: true, rosterSigners: 2, threshold: 0.5).Achieved.Should().BeFalse();

    // --- helpers ---

    private ConsensusEngine Engine()
    {
        var host = new Mock<IHostEnvironment>();
        host.Setup(h => h.EnvironmentName).Returns(Environments.Production);
        return new ConsensusEngine(
            _peer.Object, _wallet.Object, _register.Object, _structural.Object, _validation.Object, _registry.Object,
            Options.Create(new ConsensusConfiguration()),
            Options.Create(new ValidatorConfiguration { ValidatorId = "validator-self", SystemWalletAddress = "system-wallet" }),
            host.Object, new Mock<ILogger<ConsensusEngine>>().Object,
            _crypto, _roster.Object, _hasher, _merkle);
    }

    private sealed record Keys(byte[] Public, byte[] Private);

    private async Task<Keys> KeysAsync()
    {
        var set = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        return new Keys(set.PublicKey.Key!, set.PrivateKey.Key!);
    }

    private static ValidatorRosterEntry Entry(Keys keys, string context = SorchaDerivationPaths.DocketSigning) => new()
    {
        ValidatorId = "ws1-node",
        PublicKey = Convert.ToBase64String(keys.Public),
        Algorithm = SignatureAlgorithm.ED25519,
        DerivationContext = context,
        Status = ValidatorKeyStatus.Active,
        AuthorizedAt = DateTimeOffset.UtcNow,
    };

    private void SealedRoster(params ValidatorRosterEntry[] entries) =>
        _roster.Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdminRoster
            {
                RegisterId = RegisterId,
                ControlRecord = new RegisterControlRecord { Validators = new ValidatorRoster { Validators = [.. entries] } },
            });

    private void PreviousDocketExists(Docket docket) =>
        _register.Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new DocketModel
            {
                DocketId = "prev",
                RegisterId = docket.RegisterId,
                DocketNumber = docket.DocketNumber - 1,
                DocketHash = docket.PreviousHash!,
                CreatedAt = docket.CreatedAt,
                ProposerValidatorId = "p",
                MerkleRoot = "m",
                Transactions = [],
            });

    private static Transaction Transaction(string id, DateTimeOffset createdAt, string payloadJson = """{"data":"x"}""") => new()
    {
        TransactionId = id,
        RegisterId = RegisterId,
        BlueprintId = "bp",
        ActionId = "1",
        Payload = JsonDocument.Parse(payloadJson).RootElement,
        PayloadHash = "payload-hash-" + id,
        CreatedAt = createdAt,
        Signatures = [new RegisterSignature { PublicKey = [1], SignatureValue = [2], Algorithm = "ED25519", SignedAt = createdAt }],
    };

    private async Task<Docket> DocketAsync(Keys proposer, long number, IReadOnlyList<ValidatorRosterEntry>? genesisRoster = null)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var transactions = new List<Transaction> { Transaction("tx-1", createdAt) };
        if (genesisRoster is not null)
        {
            var control = new RegisterControlRecord
            {
                RegisterId = RegisterId,
                Name = "r",
                CreatedAt = createdAt,
                Validators = new ValidatorRoster { Validators = [.. genesisRoster] },
            };
            transactions.Add(Transaction("tx-genesis-control", createdAt, JsonSerializer.Serialize(control)));
        }

        var previousHash = number > 0 ? new string('a', 64) : null;
        var merkleRoot = _merkle.ComputeMerkleRoot(
            transactions.Select(t => _hasher.ComputeTransactionHash(t.TransactionId, t.PayloadHash, t.CreatedAt)).ToList());
        var hash = _hasher.ComputeDocketHash(RegisterId, number, previousHash, merkleRoot, createdAt);
        var signature = (await _crypto.SignAsync(Convert.FromHexString(hash), (byte)WalletNetworks.ED25519, proposer.Private)).Value!;

        return new Docket
        {
            DocketId = hash,
            RegisterId = RegisterId,
            DocketNumber = number,
            PreviousHash = previousHash,
            DocketHash = hash,
            CreatedAt = createdAt,
            Transactions = transactions,
            Status = DocketStatus.Proposed,
            ProposerValidatorId = "validator-a",
            ProposerSignature = new RegisterSignature
            {
                PublicKey = proposer.Public, SignatureValue = signature, Algorithm = "ED25519", SignedAt = createdAt,
            },
            MerkleRoot = merkleRoot,
        };
    }

    private static Docket Clone(Docket d, DateTimeOffset createdAt) => new()
    {
        DocketId = d.DocketId, RegisterId = d.RegisterId, DocketNumber = d.DocketNumber, PreviousHash = d.PreviousHash,
        DocketHash = d.DocketHash, CreatedAt = createdAt, Transactions = d.Transactions, Status = d.Status,
        ProposerValidatorId = d.ProposerValidatorId, ProposerSignature = d.ProposerSignature, MerkleRoot = d.MerkleRoot,
    };

    private async Task<ConsensusVote> VoteAsync(
        Keys voter, Docket docket, string validatorId, string? docketHash = null,
        bool signedApproval = true, bool legacyDigest = false)
    {
        var digest = legacyDigest
            ? ConsensusSignatureVerifier.DocketDigest(docket.DocketHash)!
            : VoteSigningHelper.VoteDigest(docket.RegisterId, docket.DocketHash, signedApproval, validatorId);
        var signature = (await _crypto.SignAsync(digest, (byte)WalletNetworks.ED25519, voter.Private)).Value!;
        return new ConsensusVote
        {
            VoteId = Guid.NewGuid().ToString(),
            DocketId = docket.DocketId,
            ValidatorId = validatorId,
            Decision = VoteDecision.Approve,
            VotedAt = DateTimeOffset.UtcNow,
            DocketHash = docketHash ?? docket.DocketHash,
            ValidatorSignature = new RegisterSignature
            {
                PublicKey = voter.Public, SignatureValue = signature, Algorithm = "ED25519", SignedAt = DateTimeOffset.UtcNow,
            },
        };
    }
}
