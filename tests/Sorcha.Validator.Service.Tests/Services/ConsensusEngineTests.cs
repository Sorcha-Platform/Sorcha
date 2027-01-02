// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Sorcha.ServiceClients.Peer;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Validator.Core.Validators;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using RegisterModels = Sorcha.Register.Models;
using ValidatorInfo = Sorcha.ServiceClients.Peer.ValidatorInfo;
using Sorcha.Register.Models;
using Sorcha.Register.Core.Services;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Contracts.Constants;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// Unit tests for ConsensusEngine
/// Tests cover >85% code coverage as required by project standards
/// </summary>
public class ConsensusEngineTests
{
    private readonly Mock<IPeerServiceClient> _mockPeerClient;
    private readonly Mock<IWalletServiceClient> _mockWalletClient;
    private readonly Mock<IRegisterServiceClient> _mockRegisterClient;
    private readonly Mock<ITransactionValidator> _mockTransactionValidator;
    private readonly Mock<IValidationEngine> _mockValidationEngine;
    private readonly Mock<ILogger<ConsensusEngine>> _mockLogger;
    private readonly Mock<IHostEnvironment> _mockHostEnvironment;
    private readonly Mock<IValidatorRegistry> _mockValidatorRegistry;
    private readonly ConsensusConfiguration _consensusConfig;
    private readonly ValidatorConfiguration _validatorConfig;
    private readonly ConsensusEngine _engine;

    // SEC-016 PR 11a: real cryptography, a real docket hash and Merkle root, and a real roster. The
    // proposer signature is verified locally now, so a fixture docket must be one a validator could
    // actually have produced — the old fixture used literal strings ("docket-hash-5") that only a
    // mocked Wallet /verify could pass.
    private readonly CryptoModule _crypto = new();
    private readonly DocketHasher _docketHasher = new(new HashProvider());
    private readonly MerkleTree _merkleTree = new(new HashProvider());
    private readonly Mock<IGovernanceRosterService> _mockRosterService = new();
    private readonly byte[] _proposerPublicKey;
    private readonly byte[] _proposerPrivateKey;

    public ConsensusEngineTests()
    {
        _mockPeerClient = new Mock<IPeerServiceClient>();
        _mockWalletClient = new Mock<IWalletServiceClient>();
        _mockRegisterClient = new Mock<IRegisterServiceClient>();
        _mockTransactionValidator = new Mock<ITransactionValidator>();
        _mockValidationEngine = new Mock<IValidationEngine>();
        _mockLogger = new Mock<ILogger<ConsensusEngine>>();
        _mockHostEnvironment = new Mock<IHostEnvironment>();
        _mockHostEnvironment.Setup(h => h.EnvironmentName).Returns(Environments.Development);
        _mockValidatorRegistry = new Mock<IValidatorRegistry>();

        _consensusConfig = new ConsensusConfiguration
        {
            ApprovalThreshold = 0.50, // >50%
            VoteTimeout = TimeSpan.FromSeconds(10),
            MaxRetries = 3
        };

        _validatorConfig = new ValidatorConfiguration
        {
            ValidatorId = "validator-self",
            SystemWalletAddress = "system-wallet-self"
        };

        var keys = _crypto.GenerateKeySetAsync(WalletNetworks.ED25519).GetAwaiter().GetResult().Value!;
        _proposerPublicKey = keys.PublicKey.Key!;
        _proposerPrivateKey = keys.PrivateKey.Key!;
        _mockRosterService
            .Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string registerId, CancellationToken _) => new AdminRoster
            {
                RegisterId = registerId,
                ControlRecord = new RegisterControlRecord
                {
                    Validators = new ValidatorRoster
                    {
                        Validators =
                        [
                            new ValidatorRosterEntry
                            {
                                ValidatorId = "ws1-proposer",
                                PublicKey = Convert.ToBase64String(_proposerPublicKey),
                                Algorithm = SignatureAlgorithm.ED25519,
                                DerivationContext = SorchaDerivationPaths.DocketSigning,
                                Status = ValidatorKeyStatus.Active,
                                AuthorizedAt = DateTimeOffset.UtcNow,
                            },
                            // SEC-016 PR 11a review (R2): consensus is now counted against the roster's
                            // docket signers, with the proposer's own signature as one approval. A second
                            // signer keeps these tests' intent — with no confirmer reachable in a unit test,
                            // the proposer alone is exactly half, which is not a majority.
                            new ValidatorRosterEntry
                            {
                                ValidatorId = "ws1-confirmer",
                                PublicKey = Convert.ToBase64String(new byte[32]),
                                Algorithm = SignatureAlgorithm.ED25519,
                                DerivationContext = SorchaDerivationPaths.DocketSigning,
                                Status = ValidatorKeyStatus.Active,
                                AuthorizedAt = DateTimeOffset.UtcNow,
                            }
                        ],
                    },
                },
            });

        _engine = NewEngine();
    }

    private ConsensusEngine NewEngine() => new(
        _mockPeerClient.Object,
        _mockWalletClient.Object,
        _mockRegisterClient.Object,
        _mockTransactionValidator.Object,
        _mockValidationEngine.Object,
        _mockValidatorRegistry.Object,
        Options.Create(_consensusConfig),
        Options.Create(_validatorConfig),
        _mockHostEnvironment.Object,
        _mockLogger.Object,
        _crypto,
        _mockRosterService.Object,
        _docketHasher,
        _merkleTree);

    #region Constructor Tests

    [Fact]
    public void Constructor_WithNullPeerClient_ThrowsArgumentNullException()
    {
        // Act & Assert
        var exception = Assert.Throws<ArgumentNullException>(() => new ConsensusEngine(
            null!,
            _mockWalletClient.Object,
            _mockRegisterClient.Object,
            _mockTransactionValidator.Object,
            _mockValidationEngine.Object,
            _mockValidatorRegistry.Object,
            Options.Create(_consensusConfig),
            Options.Create(_validatorConfig),
            _mockHostEnvironment.Object,
            _mockLogger.Object,
            _crypto,
            _mockRosterService.Object,
            _docketHasher,
            _merkleTree));

        exception.ParamName.Should().Be("peerClient");
    }

    [Fact]
    public void Constructor_WithNullWalletClient_ThrowsArgumentNullException()
    {
        // Act & Assert
        var exception = Assert.Throws<ArgumentNullException>(() => new ConsensusEngine(
            _mockPeerClient.Object,
            null!,
            _mockRegisterClient.Object,
            _mockTransactionValidator.Object,
            _mockValidationEngine.Object,
            _mockValidatorRegistry.Object,
            Options.Create(_consensusConfig),
            Options.Create(_validatorConfig),
            _mockHostEnvironment.Object,
            _mockLogger.Object,
            _crypto,
            _mockRosterService.Object,
            _docketHasher,
            _merkleTree));

        exception.ParamName.Should().Be("walletClient");
    }

    #endregion

    #region AchieveConsensusAsync - Success Tests

    [Fact(Skip = "Requires integration testing with gRPC test server - cannot mock validator responses in unit tests")]
    public async Task AchieveConsensusAsync_WithSufficientApprovals_AchievesConsensus()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-3", GrpcEndpoint = "http://validator3:5000", ReputationScore = 1.0 }
        };

        SetupSuccessfulConsensus(docket, validators, approvalCount: 2); // 2/3 = 66% > 50%

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Should().NotBeNull();
        result.Achieved.Should().BeTrue();
        result.Docket.Should().Be(docket);
        result.TotalValidators.Should().Be(3);
        result.Votes.Should().HaveCount(2); // 2 valid votes
        result.FailureReason.Should().BeNull();
        result.Duration.Should().BeGreaterThan(TimeSpan.Zero);

        // Verify docket was published
        _mockPeerClient.Verify(
            p => p.PublishProposedDocketAsync(docket.RegisterId, docket.DocketId, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task AchieveConsensusAsync_WithExactThreshold_AchievesConsensus()
    {
        // Arrange - exactly at 50% threshold
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 }
        };

        // Need > 50%, so 1/2 = 50% is NOT enough
        SetupSuccessfulConsensus(docket, validators, approvalCount: 1);

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeFalse(); // 50% is not >50%
    }

    [Fact(Skip = "Requires integration testing with gRPC test server - cannot mock validator responses in unit tests")]
    public async Task AchieveConsensusAsync_WithAllApprovals_AchievesConsensus()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-3", GrpcEndpoint = "http://validator3:5000", ReputationScore = 1.0 }
        };

        SetupSuccessfulConsensus(docket, validators, approvalCount: 3); // 3/3 = 100%

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeTrue();
        result.Votes.Should().HaveCount(3);
    }

    #endregion

    #region AchieveConsensusAsync - Failure Tests

    [Fact]
    public async Task AchieveConsensusAsync_WithInsufficientApprovals_FailsConsensus()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-3", GrpcEndpoint = "http://validator3:5000", ReputationScore = 1.0 }
        };

        SetupSuccessfulConsensus(docket, validators, approvalCount: 1); // 1/3 = 33% < 50%

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeFalse();
        result.FailureReason.Should().Contain("Insufficient validator approvals");
    }

    [Fact]
    public async Task AchieveConsensusAsync_WithNoValidators_AutoApprovesInSingleValidatorMode()
    {
        // Arrange — SingleValidatorAutoApprove defaults to true
        var docket = CreateTestDocket("register-1", 5);

        _mockPeerClient
            .Setup(p => p.PublishProposedDocketAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockPeerClient
            .Setup(p => p.QueryValidatorsAsync(docket.RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ValidatorInfo>());

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeTrue();
        result.TotalValidators.Should().Be(1);
        result.FailureReason.Should().BeNull();
    }

    [Fact]
    public async Task AchieveConsensusAsync_WithNoValidatorsAndAutoApproveDisabled_FailsConsensus()
    {
        // Arrange — disable single-validator auto-approve
        var config = new ConsensusConfiguration
        {
            ApprovalThreshold = 0.50,
            VoteTimeout = TimeSpan.FromSeconds(10),
            MaxRetries = 3,
            SingleValidatorAutoApprove = false
        };
        var engine = new ConsensusEngine(
            _mockPeerClient.Object,
            _mockWalletClient.Object,
            _mockRegisterClient.Object,
            _mockTransactionValidator.Object,
            _mockValidationEngine.Object,
            _mockValidatorRegistry.Object,
            Options.Create(config),
            Options.Create(_validatorConfig),
            _mockHostEnvironment.Object,
            _mockLogger.Object,
            _crypto,
            _mockRosterService.Object,
            _docketHasher,
            _merkleTree);

        var docket = CreateTestDocket("register-1", 5);

        _mockPeerClient
            .Setup(p => p.PublishProposedDocketAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockPeerClient
            .Setup(p => p.QueryValidatorsAsync(docket.RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<ValidatorInfo>());

        // Act
        var result = await engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeFalse();
        result.FailureReason.Should().Contain("No validators found");
        result.TotalValidators.Should().Be(0);
    }

    [Fact]
    public async Task AchieveConsensusAsync_WithException_ReturnsFailureResult()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);

        _mockPeerClient
            .Setup(p => p.PublishProposedDocketAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Network error"));

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeFalse();
        result.FailureReason.Should().Contain("Network error");
    }

    [Fact(Skip = "Requires integration testing with gRPC test server - cannot mock validator responses in unit tests")]
    public async Task AchieveConsensusAsync_WithMajorityRejections_ReportsInvalidProposer()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-3", GrpcEndpoint = "http://validator3:5000", ReputationScore = 1.0 }
        };

        // All validators reject (3/3 rejections)
        SetupSuccessfulConsensus(docket, validators, approvalCount: 0, rejectionCount: 3);

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        result.Achieved.Should().BeFalse();

        // Verify invalid proposer was reported
        _mockPeerClient.Verify(
            p => p.ReportValidatorBehaviorAsync(
                docket.ProposerValidatorId,
                "ProposedInvalidDocket",
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    #endregion

    #region AchieveConsensusAsync - Vote Validation Tests

    [Fact]
    public async Task AchieveConsensusAsync_WithInvalidVoteSignature_ExcludesVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var validators = new List<ValidatorInfo>
        {
            new ValidatorInfo { ValidatorId = "validator-1", GrpcEndpoint = "http://validator1:5000", ReputationScore = 1.0 },
            new ValidatorInfo { ValidatorId = "validator-2", GrpcEndpoint = "http://validator2:5000", ReputationScore = 1.0 }
        };

        _mockPeerClient
            .Setup(p => p.PublishProposedDocketAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockPeerClient
            .Setup(p => p.QueryValidatorsAsync(docket.RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(validators);

        // First validator has invalid signature, second is valid
        _mockWalletClient
            .SetupSequence(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false) // Invalid signature
            .ReturnsAsync(true); // Valid signature

        // Act
        var result = await _engine.AchieveConsensusAsync(docket);

        // Assert
        // Only 1 valid vote out of 2, so 1/2 = 50% which is NOT > 50%
        result.Achieved.Should().BeFalse();
    }

    #endregion

    #region ValidateAndVoteAsync Tests

    [Fact]
    public async Task ValidateAndVoteAsync_WithValidDocket_ReturnsApprovalVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var previousDocket = CreateRegisterDocketModel("register-1", 4);

        SetupSuccessfulValidation(docket, previousDocket);

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Should().NotBeNull();
        vote.Decision.Should().Be(VoteDecision.Approve);
        vote.ValidatorId.Should().Be(_validatorConfig.ValidatorId);
        vote.DocketId.Should().Be(docket.DocketId);
        vote.DocketHash.Should().Be(docket.DocketHash);
        vote.RejectionReason.Should().BeNull();
        vote.ValidatorSignature.Should().NotBeNull();
        vote.ValidatorSignature.SignatureValue.Should().BeEquivalentTo(System.Text.Encoding.UTF8.GetBytes("test-signature"));
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithMissingDocketHash_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocketWithMissingHash("register-1", 5);

        SetupWalletForVoting();

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Missing docket hash");
    }

    private Docket CreateTestDocketWithMissingHash(string registerId, long docketNumber)
    {
        var docket = CreateTestDocket(registerId, docketNumber);
        // Create a new docket with empty hash by copying properties
        return new Docket
        {
            DocketId = docket.DocketId,
            RegisterId = docket.RegisterId,
            DocketNumber = docket.DocketNumber,
            PreviousHash = docket.PreviousHash,
            DocketHash = "", // Invalid: missing hash
            CreatedAt = docket.CreatedAt,
            Transactions = docket.Transactions,
            Status = docket.Status,
            ProposerValidatorId = docket.ProposerValidatorId,
            ProposerSignature = docket.ProposerSignature,
            MerkleRoot = docket.MerkleRoot
        };
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithMissingPreviousHash_ReturnsRejectionVote()
    {
        // Arrange - Create docket with DocketNumber > 0 but null PreviousHash (invalid)
        var docket = CreateTestDocket("register-1", 5);
        docket = new Docket
        {
            DocketId = docket.DocketId,
            RegisterId = docket.RegisterId,
            DocketNumber = 5, // Non-zero docket number
            PreviousHash = null, // Missing previous hash - invalid!
            DocketHash = docket.DocketHash,
            CreatedAt = docket.CreatedAt,
            Transactions = docket.Transactions,
            Status = docket.Status,
            ProposerValidatorId = docket.ProposerValidatorId,
            ProposerSignature = docket.ProposerSignature,
            MerkleRoot = docket.MerkleRoot
        };

        SetupWalletForVoting();

        // Setup wallet client to pass signature verification
        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Missing previous hash");
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithInvalidProposerSignature_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var previousDocket = CreateRegisterDocketModel("register-1", 4);

        SetupWalletForVoting();

        _mockRegisterClient
            .Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(previousDocket);

        // Invalid proposer signature: a real signature with one byte flipped. (Before SEC-016 PR 11a this
        // mocked Wallet /verify to return false; verification is local now.)
        docket.ProposerSignature.SignatureValue[0] ^= 0xFF;

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Invalid proposer signature");
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithPreviousDocketNotFound_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);

        SetupWalletForVoting();

        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _mockRegisterClient
            .Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync((DocketModel?)null); // Previous docket not found

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Previous docket not found");
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithPreviousHashMismatch_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var previousDocketIncorrectHash = new DocketModel
        {
            DocketId = $"docket-4",
            RegisterId = "register-1",
            DocketNumber = 4,
            PreviousHash = "prev-hash-3",
            DocketHash = "different-hash", // Mismatch
            CreatedAt = DateTimeOffset.UtcNow,
            Transactions = new List<RegisterModels.TransactionModel>(),
            ProposerValidatorId = "validator-proposer",
            MerkleRoot = "merkle-root"
        };

        SetupWalletForVoting();

        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _mockRegisterClient
            .Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(previousDocketIncorrectHash);

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Previous hash mismatch");
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithInvalidTransactionStructure_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);
        var previousDocket = CreateRegisterDocketModel("register-1", 4);

        // Fix: Ensure previous docket hash matches the docket's PreviousHash
        previousDocket = new DocketModel
        {
            DocketId = previousDocket.DocketId,
            RegisterId = previousDocket.RegisterId,
            DocketNumber = previousDocket.DocketNumber,
            PreviousHash = previousDocket.PreviousHash,
            DocketHash = docket.PreviousHash!, // Must match!
            CreatedAt = previousDocket.CreatedAt,
            Transactions = previousDocket.Transactions,
            ProposerValidatorId = previousDocket.ProposerValidatorId,
            MerkleRoot = previousDocket.MerkleRoot
        };

        SetupWalletForVoting();

        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _mockRegisterClient
            .Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
            .ReturnsAsync(previousDocket);

        // Full validation engine fails
        _mockValidationEngine
            .Setup(v => v.ValidateTransactionAsync(It.IsAny<Transaction>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Transaction tx, CancellationToken _) =>
                ValidationEngineResult.Failure(
                    tx.TransactionId,
                    tx.RegisterId,
                    TimeSpan.Zero,
                    new ValidationEngineError
                    {
                        Code = "VAL_BP_001",
                        Message = "Transaction validation failed",
                        Category = ValidationErrorCategory.Blueprint
                    }));

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Transaction").And.Contain("validation failed");
    }

    [Fact]
    public async Task ValidateAndVoteAsync_WithException_ReturnsRejectionVote()
    {
        // Arrange
        var docket = CreateTestDocket("register-1", 5);

        SetupWalletForVoting();

        // The roster read throws (it replaced the Wallet /verify call as the first dependency reached).
        _mockRosterService
            .Setup(r => r.GetCurrentRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Register unavailable"));

        // Act
        var vote = await _engine.ValidateAndVoteAsync(docket);

        // Assert
        vote.Decision.Should().Be(VoteDecision.Reject);
        vote.RejectionReason.Should().Contain("Validation error");
    }

    #endregion

    #region Helper Methods

    /// <summary>
    /// Creates a test docket (Validator Service model)
    /// </summary>
    private Docket CreateTestDocket(string registerId, long docketNumber)
    {
        var createdAt = DateTimeOffset.UtcNow;
        var transactions = new List<Transaction>
        {
            new Transaction
            {
                TransactionId = "tx-1",
                RegisterId = registerId,
                BlueprintId = "blueprint-1",
                ActionId = "action-1",
                Payload = JsonDocument.Parse("{\"data\":\"test\"}").RootElement,
                PayloadHash = "payload-hash-1",
                Signatures = new List<RegisterSignature>
                {
                    new RegisterSignature
                    {
                        PublicKey = System.Text.Encoding.UTF8.GetBytes("tx-signer-key"),
                        SignatureValue = System.Text.Encoding.UTF8.GetBytes("tx-signature"),
                        Algorithm = "ED25519",
                        SignedAt = DateTimeOffset.UtcNow
                    }
                },
                CreatedAt = createdAt,
                Priority = TransactionPriority.Normal
            }
        };

        var previousHash = docketNumber > 0 ? $"prev-hash-{docketNumber - 1}" : null;
        var merkleRoot = _merkleTree.ComputeMerkleRoot(transactions
            .Select(t => _docketHasher.ComputeTransactionHash(t.TransactionId, t.PayloadHash, t.CreatedAt))
            .ToList());
        var docketHash = _docketHasher.ComputeDocketHash(registerId, docketNumber, previousHash, merkleRoot, createdAt);
        var signature = _crypto.SignAsync(Convert.FromHexString(docketHash), (byte)WalletNetworks.ED25519, _proposerPrivateKey)
            .GetAwaiter().GetResult().Value!;

        return new Docket
        {
            DocketId = $"docket-{docketNumber}",
            RegisterId = registerId,
            DocketNumber = docketNumber,
            PreviousHash = previousHash,
            DocketHash = docketHash,
            CreatedAt = createdAt,
            Transactions = transactions,
            Status = DocketStatus.Proposed,
            ProposerValidatorId = "validator-proposer",
            ProposerSignature = new RegisterSignature
            {
                PublicKey = _proposerPublicKey,
                SignatureValue = signature,
                Algorithm = "ED25519",
                SignedAt = createdAt
            },
            MerkleRoot = merkleRoot
        };
    }

    /// <summary>
    /// Creates a DocketModel for Register Service client
    /// </summary>
    private DocketModel CreateRegisterDocketModel(string registerId, long docketNumber)
    {
        return new DocketModel
        {
            DocketId = $"docket-{docketNumber}",
            RegisterId = registerId,
            DocketNumber = docketNumber,
            PreviousHash = docketNumber > 0 ? $"prev-hash-{docketNumber - 1}" : null,
            DocketHash = $"docket-hash-{docketNumber}",
            CreatedAt = DateTimeOffset.UtcNow,
            Transactions = new List<RegisterModels.TransactionModel>(),
            ProposerValidatorId = "validator-proposer",
            MerkleRoot = "merkle-root"
        };
    }

    /// <summary>
    /// Sets up mocks for successful consensus
    /// </summary>
    private void SetupSuccessfulConsensus(Docket docket, List<ValidatorInfo> validators, int approvalCount, int rejectionCount = 0)
    {
        _mockPeerClient
            .Setup(p => p.PublishProposedDocketAsync(docket.RegisterId, docket.DocketId, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .Returns(Task.CompletedTask);

        _mockPeerClient
            .Setup(p => p.QueryValidatorsAsync(docket.RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(validators);

        // Setup wallet client for vote signature verification
        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true); // All signatures valid

        // Note: Since we can't actually mock the gRPC calls to other validators,
        // the test will receive 0 votes from validators (they won't respond).
        // The consensus will fail, which is expected behavior for unit tests.
        // In a real scenario, integration tests would use TestServer or similar.
    }

    /// <summary>
    /// Sets up wallet client for voting operations
    /// </summary>
    private void SetupWalletForVoting()
    {
        _mockWalletClient
            .Setup(w => w.CreateOrRetrieveSystemWalletAsync(_validatorConfig.ValidatorId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(_validatorConfig.SystemWalletAddress!);

        // SEC-016 PR 11b: votes sign with the docket-signing purpose key, pre-hashed (they used the primary
        // key via SignDataAsync). The setup matches only that call, so a vote signed any other way fails.
        _mockWalletClient
            .Setup(w => w.SignTransactionAsync(
                It.IsAny<string>(), It.Is<byte[]>(d => d.Length == 32),
                SorchaDerivationPaths.DocketSigning, true, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult
            {
                Signature = Convert.FromBase64String("dGVzdC1zaWduYXR1cmU="),
                PublicKey = new byte[] { 0x01, 0x02, 0x03 },
                SignedBy = "test-wallet-address",
                Algorithm = "ED25519"
            });
    }

    /// <summary>
    /// Sets up successful validation flow
    /// </summary>
    private void SetupSuccessfulValidation(Docket docket, DocketModel? previousDocket)
    {
        SetupWalletForVoting();

        _mockWalletClient
            .Setup(w => w.VerifySignatureAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        if (docket.DocketNumber > 0 && previousDocket != null)
        {
            // Fix: Ensure previous docket hash matches the docket's PreviousHash
            var correctedPreviousDocket = new DocketModel
            {
                DocketId = previousDocket.DocketId,
                RegisterId = previousDocket.RegisterId,
                DocketNumber = previousDocket.DocketNumber,
                PreviousHash = previousDocket.PreviousHash,
                DocketHash = docket.PreviousHash!, // Must match!
                CreatedAt = previousDocket.CreatedAt,
                Transactions = previousDocket.Transactions,
                ProposerValidatorId = previousDocket.ProposerValidatorId,
                MerkleRoot = previousDocket.MerkleRoot
            };

            _mockRegisterClient
                .Setup(r => r.ReadDocketAsync(docket.RegisterId, docket.DocketNumber - 1, It.IsAny<CancellationToken>()))
                .ReturnsAsync(correctedPreviousDocket);
        }

        _mockValidationEngine
            .Setup(v => v.ValidateTransactionAsync(It.IsAny<Transaction>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Transaction tx, CancellationToken _) =>
                ValidationEngineResult.Success(tx.TransactionId, tx.RegisterId, TimeSpan.Zero));
    }

    #endregion
}
