// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Register.Core.Managers;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.Register.Service.Services;
using Sorcha.Register.Service.Services.Interfaces;
using Sorcha.ServiceClients.Peer;
using Sorcha.ServiceClients.SystemWallet;
using Sorcha.ServiceClients.Validator;
using Sorcha.ServiceClients.Wallet;
using Xunit;

namespace Sorcha.Register.Service.Tests.Unit;

/// <summary>
/// Unit tests for RegisterCreationOrchestrator
/// </summary>
public class RegisterCreationOrchestratorTests
{
    private readonly Mock<ILogger<RegisterCreationOrchestrator>> _mockLogger;
    private readonly Mock<RegisterManager> _mockRegisterManager;
    private readonly Mock<TransactionManager> _mockTransactionManager;
    private readonly Mock<IWalletServiceClient> _mockWalletClient;
    private readonly Mock<IHashProvider> _mockHashProvider;
    private readonly Mock<ICryptoModule> _mockCryptoModule;
    private readonly Mock<IValidatorServiceClient> _mockValidatorClient;
    private readonly Mock<ISystemWalletSigningService> _mockSigningService;
    private readonly Mock<IPendingRegistrationStore> _mockPendingStore;
    private readonly Mock<IPeerServiceClient> _mockPeerClient;
    private readonly Mock<ITenantSubscriptionClient> _mockTenantSubscriptionClient;
    private readonly Mock<IBloomFilterRebuilder> _mockBloomFilterRebuilder;
    private readonly RegisterCreationOrchestrator _orchestrator;

    public RegisterCreationOrchestratorTests()
    {
        _mockLogger = new Mock<ILogger<RegisterCreationOrchestrator>>();
        // RegisterManager's ctor takes two required and two optional parameters
        // (ISubscriptionServiceClient?, ILogger<RegisterManager>?). Default parameter
        // values are a compile-time feature — Moq uses reflection via Castle DynamicProxy,
        // which requires every parameter to be supplied explicitly. Passing nulls for the
        // optionals matches the production default behaviour.
        _mockRegisterManager = new Mock<RegisterManager>(
            Mock.Of<Sorcha.Register.Core.Storage.IRegisterRepository>(),
            Mock.Of<Sorcha.Register.Core.Events.IEventPublisher>(),
            null!,
            null!);
        _mockTransactionManager = new Mock<TransactionManager>(
            Mock.Of<Sorcha.Register.Core.Storage.IRegisterRepository>(),
            Mock.Of<Sorcha.Register.Core.Events.IEventPublisher>());
        _mockWalletClient = new Mock<IWalletServiceClient>();
        _mockHashProvider = new Mock<IHashProvider>();
        _mockCryptoModule = new Mock<ICryptoModule>();
        _mockValidatorClient = new Mock<IValidatorServiceClient>();
        _mockSigningService = new Mock<ISystemWalletSigningService>();

        // Default signing service setup
        _mockSigningService
            .Setup(s => s.SignAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SystemSignResult
            {
                Signature = new byte[] { 1, 2, 3, 4 },
                PublicKey = new byte[] { 5, 6, 7, 8 },
                Algorithm = "ED25519",
                WalletAddress = "system-wallet-001"
            });

        // Default generic submission setup
        _mockValidatorClient
            .Setup(v => v.SubmitTransactionAsync(
                It.IsAny<TransactionSubmission>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionSubmissionResult
            {
                Success = true,
                TransactionId = "tx-placeholder",
                RegisterId = "reg-placeholder",
                AddedAt = DateTimeOffset.UtcNow
            });

        _mockPendingStore = new Mock<IPendingRegistrationStore>();
        _mockPeerClient = new Mock<IPeerServiceClient>();

        // Default: UpdateRegisterStatusAsync returns the register with new status
        _mockRegisterManager
            .Setup(m => m.UpdateRegisterStatusAsync(
                It.IsAny<string>(),
                It.IsAny<Sorcha.Register.Models.Enums.RegisterStatus>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string id, Sorcha.Register.Models.Enums.RegisterStatus status, CancellationToken _) =>
                new Sorcha.Register.Models.Register { Id = id, Status = status });

        // Default pending store behavior: store and retrieve
        var store = new Dictionary<string, PendingRegistration>();
        _mockPendingStore
            .Setup(s => s.Add(It.IsAny<string>(), It.IsAny<PendingRegistration>()))
            .Callback<string, PendingRegistration>((key, value) => store[key] = value);
        _mockPendingStore
            .Setup(s => s.TryRemove(It.IsAny<string>(), out It.Ref<PendingRegistration?>.IsAny))
            .Returns((string key, out PendingRegistration? value) =>
            {
                if (store.TryGetValue(key, out var v))
                {
                    value = v;
                    store.Remove(key);
                    return true;
                }
                value = null;
                return false;
            });

        _mockTenantSubscriptionClient = new Mock<ITenantSubscriptionClient>();
        _mockTenantSubscriptionClient
            .Setup(c => c.CreateOwnerSubscriptionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        _mockBloomFilterRebuilder = new Mock<IBloomFilterRebuilder>();
        _mockBloomFilterRebuilder
            .Setup(b => b.RebuildAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BloomFilterStats(0, 1024, 3, DateTimeOffset.UtcNow));

        var relationshipNotifier = new RelationshipChangeNotifier(
            Mock.Of<Sorcha.Register.Core.LocalRelationship.IRegisterLocalRelationshipService>(),
            Mock.Of<Sorcha.Register.Core.Events.IEventPublisher>(),
            Mock.Of<ILogger<RelationshipChangeNotifier>>());

        _orchestrator = new RegisterCreationOrchestrator(
            _mockLogger.Object,
            _mockRegisterManager.Object,
            _mockTransactionManager.Object,
            _mockWalletClient.Object,
            _mockHashProvider.Object,
            _mockCryptoModule.Object,
            _mockValidatorClient.Object,
            _mockSigningService.Object,
            _mockPendingStore.Object,
            _mockPeerClient.Object,
            _mockTenantSubscriptionClient.Object,
            _mockBloomFilterRebuilder.Object,
            relationshipNotifier);
    }

    #region InitiateAsync Tests

    [Fact]
    public async Task InitiateAsync_WithValidRequest_ShouldReturnInitiateResponse()
    {
        // Arrange
        var request = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",
            Description = "Test Description",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]); // SHA-256 hash

        // Act
        var response = await _orchestrator.InitiateAsync(request);

        // Assert
        response.Should().NotBeNull();
        response.RegisterId.Should().NotBeNullOrEmpty();
        response.RegisterId.Should().HaveLength(32); // GUID without hyphens
        response.AttestationsToSign.Should().HaveCount(1);
        response.AttestationsToSign[0].Role.Should().Be(RegisterRole.Owner);
        response.AttestationsToSign[0].AttestationData.Subject.Should().Be("did:sorcha:w:wallet-001");
        response.AttestationsToSign[0].DataToSign.Should().NotBeNullOrEmpty();
        response.Nonce.Should().NotBeNullOrEmpty();
        response.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task InitiateAsync_WithAdditionalAdmins_ShouldIncludeAllAttestations()
    {
        // Arrange
        var request = new InitiateRegisterCreationRequest
        {
            Name = "Multi-Admin Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            },
            AdditionalAdmins = new List<AdditionalAdminInfo>
            {
                new()
                {
                    UserId = "user-002",
                    WalletId = "wallet-002",
                    Role = RegisterRole.Admin
                },
                new()
                {
                    UserId = "user-003",
                    WalletId = "wallet-003",
                    Role = RegisterRole.Auditor
                }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        // Act
        var response = await _orchestrator.InitiateAsync(request);

        // Assert
        response.AttestationsToSign.Should().HaveCount(3);
        response.AttestationsToSign[0].Role.Should().Be(RegisterRole.Owner);
        response.AttestationsToSign[0].AttestationData.Subject.Should().Be("did:sorcha:w:wallet-001");
        response.AttestationsToSign[1].Role.Should().Be(RegisterRole.Admin);
        response.AttestationsToSign[1].AttestationData.Subject.Should().Be("did:sorcha:w:wallet-002");
        response.AttestationsToSign[2].Role.Should().Be(RegisterRole.Auditor);
        response.AttestationsToSign[2].AttestationData.Subject.Should().Be("did:sorcha:w:wallet-003");
    }

    [Fact]
    public async Task InitiateAsync_ShouldComputeCanonicalJsonHash()
    {
        // Arrange
        var request = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        byte[]? capturedBytes = null;
        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Callback<byte[], HashType>((data, _) => capturedBytes = data)
            .Returns(new byte[32]);

        // Act
        await _orchestrator.InitiateAsync(request);

        // Assert
        capturedBytes.Should().NotBeNull();
        var json = Encoding.UTF8.GetString(capturedBytes!);
        json.Should().Contain("\"registerId\"");
        json.Should().Contain("\"registerName\"");
        json.Should().Contain("Test Register");
        _mockHashProvider.Verify(
            h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256),
            Times.Once);
    }

    [Fact]
    public async Task InitiateAsync_WithAdvertiseTrue_ShouldStoreInPending()
    {
        // Arrange
        var request = new InitiateRegisterCreationRequest
        {
            Name = "Public Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            },
            Advertise = true
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        // Act
        await _orchestrator.InitiateAsync(request);

        // Assert
        _mockPendingStore.Verify(
            s => s.Add(It.IsAny<string>(), It.Is<PendingRegistration>(p => p.Advertise)),
            Times.Once);
    }

    #endregion

    #region FinalizeAsync Tests

    [Fact]
    public async Task FinalizeAsync_WithValidSignatures_ShouldCreateRegister()
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        var createdRegister = new Sorcha.Register.Models.Register
        {
            Id = initiateResponse.RegisterId,
            Name = "Test Register",

            CreatedAt = DateTime.UtcNow
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(),
                It.IsAny<byte[]>(),
                It.IsAny<byte>(),
                It.IsAny<byte[]>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(),
                It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(createdRegister);

        // Act
        var response = await _orchestrator.FinalizeAsync(finalizeRequest);

        // Assert
        response.Should().NotBeNull();
        response.RegisterId.Should().Be(initiateResponse.RegisterId);
        response.Status.Should().Be("created");
        response.GenesisTransactionId.Should().NotBeNullOrEmpty();
        response.GenesisDocketId.Should().Be("0");

        // Verify signing service was called
        _mockSigningService.Verify(
            s => s.SignAsync(
                initiateResponse.RegisterId,
                It.IsAny<string>(),
                It.IsAny<string>(),
                "sorcha:register-control",
                "Genesis",
                It.IsAny<CancellationToken>()),
            Times.Once);

        // Verify generic submission endpoint was used (not genesis)
        _mockValidatorClient.Verify(
            v => v.SubmitTransactionAsync(
                It.Is<TransactionSubmission>(s =>
                    s.RegisterId == initiateResponse.RegisterId &&
                    s.Metadata != null &&
                    s.Metadata["Type"] == "Genesis" &&
                    s.Metadata["RegisterName"] == "Test Register"),
                It.IsAny<CancellationToken>()),
            Times.Once);

        // Default call (no caller claims) should NOT subscribe — we only
        // create owner subscriptions when the caller identity is known.
        _mockTenantSubscriptionClient.Verify(
            c => c.CreateOwnerSubscriptionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FinalizeAsync_WithCallerClaims_ShouldCreateOwnerSubscription()
    {
        // Arrange — same shape as the happy-path test, but pass caller org/user ids
        // so the orchestrator can invoke the tenant service internal endpoint.
        var callerOrgId = Guid.NewGuid();
        var callerUserId = Guid.NewGuid();

        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Smoke Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Smoke Register",
                CreatedAt = DateTime.UtcNow
            });

        // Act
        await _orchestrator.FinalizeAsync(finalizeRequest, callerOrgId, callerUserId);

        // Assert — the tenant subscription client was called exactly once with
        // the caller's org/user ids and the register id/name from the pending
        // control record (NOT from anything the caller could have spoofed).
        _mockTenantSubscriptionClient.Verify(
            c => c.CreateOwnerSubscriptionAsync(
                callerOrgId,
                initiateResponse.RegisterId,
                "Smoke Register",
                callerUserId,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FinalizeAsync_WithEmptyCallerOrg_ShouldNotCreateOwnerSubscription()
    {
        // Arrange — bootstrap-style call where no user identity exists.
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Bootstrap Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Bootstrap Register",
                CreatedAt = DateTime.UtcNow
            });

        // Act — explicit Guid.Empty for caller org means "bootstrap context,
        // skip the subscription hop". The register itself still gets created.
        await _orchestrator.FinalizeAsync(finalizeRequest, Guid.Empty, Guid.Empty);

        // Assert
        _mockTenantSubscriptionClient.Verify(
            c => c.CreateOwnerSubscriptionAsync(
                It.IsAny<Guid>(),
                It.IsAny<string>(),
                It.IsAny<string?>(),
                It.IsAny<Guid>(),
                It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task FinalizeAsync_WithInvalidNonce_ShouldThrowUnauthorizedException()
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = "invalid-nonce", // Wrong nonce
            SignedAttestations = new List<SignedAttestation>()
        };

        // Act & Assert
        var act = async () => await _orchestrator.FinalizeAsync(finalizeRequest);
        await act.Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("*nonce*");
    }

    [Fact]
    public async Task FinalizeAsync_WithExpiredPending_ShouldThrowInvalidOperationException()
    {
        // Arrange
        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = "non-existent-register",
            Nonce = "some-nonce",
            SignedAttestations = new List<SignedAttestation>()
        };

        // Act & Assert
        var act = async () => await _orchestrator.FinalizeAsync(finalizeRequest);
        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Pending registration not found*");
    }

    [Fact]
    public async Task FinalizeAsync_WithInvalidSignature_ShouldThrowUnauthorizedException()
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(),
                It.IsAny<byte[]>(),
                It.IsAny<byte>(),
                It.IsAny<byte[]>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.InvalidSignature); // Invalid signature

        // Act & Assert
        var act = async () => await _orchestrator.FinalizeAsync(finalizeRequest);
        await act.Should().ThrowAsync<UnauthorizedAccessException>()
            .WithMessage("*Invalid signature*");
    }

    [Fact]
    public async Task FinalizeAsync_ShouldRebuildBloomFilterForNewRegister()
    {
        // Wallet-create fans out to existing registers via hooks A/B/C, but a fresh
        // register has no fan-in path — without an explicit rebuild here, any wallet
        // that existed before the register is created stays invisible to the
        // InboundTransactionRouter until the next service restart triggers
        // BloomFilterStartupRebuildService. This test pins the contract: every
        // successful register creation MUST trigger a rebuild for the new register.
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Bloom Fan-In Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Bloom Fan-In Register",
                CreatedAt = DateTime.UtcNow
            });

        await _orchestrator.FinalizeAsync(finalizeRequest);

        _mockBloomFilterRebuilder.Verify(
            b => b.RebuildAsync(initiateResponse.RegisterId, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task FinalizeAsync_BloomRebuildFailure_ShouldNotFailFinalize()
    {
        // Bloom rebuild is a best-effort initialisation — a failure (Redis down,
        // wallet service unreachable, transient gRPC error) MUST not roll back a
        // successful register creation. The next BloomFilterStartupRebuildService
        // pass or admin /rebuild-index call will reconcile.
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Bloom Resilience Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Bloom Resilience Register",
                CreatedAt = DateTime.UtcNow
            });

        _mockBloomFilterRebuilder
            .Setup(b => b.RebuildAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("redis down"));

        var act = async () => await _orchestrator.FinalizeAsync(finalizeRequest);

        var response = await act.Should().NotThrowAsync();
        response.Subject.RegisterId.Should().Be(initiateResponse.RegisterId);
        response.Subject.Status.Should().Be("created");
    }

    #endregion

    #region Signature Algorithm Mapping Tests

    [Theory]
    [InlineData(SignatureAlgorithm.ED25519, WalletNetworks.ED25519)]
    [InlineData(SignatureAlgorithm.NISTP256, WalletNetworks.NISTP256)]
    [InlineData(SignatureAlgorithm.RSA4096, WalletNetworks.RSA4096)]
    public async Task FinalizeAsync_ShouldMapSignatureAlgorithmsCorrectly(
        SignatureAlgorithm inputAlgorithm,
        WalletNetworks expectedWalletNetwork)
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Test Register",

            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = inputAlgorithm
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        byte? capturedNetwork = null;
        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(),
                It.IsAny<byte[]>(),
                It.IsAny<byte>(),
                It.IsAny<byte[]>(),
                It.IsAny<CancellationToken>()))
            .Callback<byte[], byte[], byte, byte[], CancellationToken>((_, _, network, _, _) =>
                capturedNetwork = network)
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(),
                It.IsAny<bool>(),
                It.IsAny<bool>(),
                It.IsAny<string?>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(),
                It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Test Register",
    
                CreatedAt = DateTime.UtcNow
            });

        // Act
        await _orchestrator.FinalizeAsync(finalizeRequest);

        // Assert
        capturedNetwork.Should().Be((byte)expectedWalletNetwork);
    }

    #endregion

    #region SEC-016 roster algorithm (no ED25519 fallback)

    /// <summary>
    /// SEC-016 F6: the roster entry's algorithm comes from the signer. The previous
    /// <c>Enum.TryParse(...) ? a : ED25519</c> could not parse the canonical hyphenated name
    /// <c>"ML-DSA-65"</c>, so an ML-DSA-65 validator was silently recorded as Ed25519.
    /// </summary>
    [Theory]
    [InlineData("ML-DSA-65", SignatureAlgorithm.ML_DSA_65)]
    [InlineData("NISTP256", SignatureAlgorithm.NISTP256)]
    [InlineData("ED25519", SignatureAlgorithm.ED25519)]
    public async Task FinalizeAsync_RosterAlgorithm_IsTheSignersNotED25519(
        string signerAlgorithm, SignatureAlgorithm expected)
    {
        GivenSystemSigner(signerAlgorithm);

        var record = await FinalizeAndCaptureControlRecordAsync();

        record.Validators.Should().NotBeNull();
        record.Validators!.Validators.Should().HaveCount(2, "docket-signing and blueprint-publish entries");
        record.Validators.Validators.Should().OnlyContain(v => v.Algorithm == expected,
            "the roster must record the algorithm that actually signed");
    }

    [Theory]
    [InlineData("")]
    [InlineData("ED-25519-ish")]
    [InlineData("ML-KEM-768")] // a KEM cannot sign; it must not become a signing roster entry
    public async Task FinalizeAsync_RosterAlgorithmUnusable_FailsInsteadOfLabellingED25519(string signerAlgorithm)
    {
        GivenSystemSigner(signerAlgorithm);

        var act = FinalizeAndCaptureControlRecordAsync;

        await act.Should().ThrowAsync<Exception>(
            "an unknown or non-signing algorithm used to be recorded as ED25519");
        _mockRegisterManager.Verify(m => m.CreateRegisterAsync(
            It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
            It.IsAny<bool>(), It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
            It.IsAny<RegisterControlRecord?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private void GivenSystemSigner(string algorithm) =>
        _mockSigningService
            .Setup(s => s.SignAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SystemSignResult
            {
                Signature = new byte[] { 1, 2, 3, 4 },
                PublicKey = new byte[] { 5, 6, 7, 8 },
                Algorithm = algorithm,
                WalletAddress = "system-wallet-001"
            });

    private async Task<RegisterControlRecord> FinalizeAndCaptureControlRecordAsync()
    {
        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(new InitiateRegisterCreationRequest
        {
            Name = "Roster Algorithm Register",
            Owners = new List<OwnerInfo> { new() { UserId = "user-001", WalletId = "wallet-001" } }
        });

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        RegisterControlRecord? captured = null;
        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<bool>(), It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(), It.IsAny<CancellationToken>()))
            .Callback<string, bool, bool, string?, string?, bool, RegisterPurpose, RegisterSyncState?, RegisterControlRecord?, CancellationToken>(
                (_, _, _, _, _, _, _, _, record, _) => captured = record)
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Roster Algorithm Register",
                CreatedAt = DateTime.UtcNow
            });

        await _orchestrator.FinalizeAsync(new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
            {
                AttestationData = a.AttestationData,
                PublicKey = Convert.ToBase64String(new byte[32]),
                Signature = Convert.ToBase64String(new byte[64]),
                Algorithm = SignatureAlgorithm.ED25519
            }).ToList()
        });

        captured.Should().NotBeNull("FinalizeAsync should create the register with its control record");
        return captured!;
    }

    #endregion

    #region Genesis Roster Payload Projection

    /// <summary>
    /// Regression: the genesis transaction's payload MUST be wrapped in
    /// <see cref="ControlTransactionPayload"/> so <c>GovernanceRosterService.GetCurrentRosterAsync</c>
    /// can project it as the initial roster. Prior to this fix the orchestrator serialised a bare
    /// <see cref="RegisterControlRecord"/>, which deserialised silently into a default-empty
    /// payload (Roster.Attestations == 0) and surfaced as <c>members: []</c> on
    /// <c>GET /api/registers/{id}/governance/roster</c> — the F142 PublishGate then 403'd the
    /// Owner because the roster had no matching member.
    /// </summary>
    [Fact]
    public async Task FinalizeAsync_GenesisPayloadIsControlTransactionPayloadShape()
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Roster Projection Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Roster Projection Register",
                CreatedAt = DateTime.UtcNow
            });

        TransactionSubmission? capturedSubmission = null;
        _mockValidatorClient
            .Setup(v => v.SubmitTransactionAsync(
                It.IsAny<TransactionSubmission>(),
                It.IsAny<CancellationToken>()))
            .Callback<TransactionSubmission, CancellationToken>((s, _) => capturedSubmission = s)
            .ReturnsAsync(new TransactionSubmissionResult
            {
                Success = true,
                TransactionId = "tx-genesis",
                RegisterId = initiateResponse.RegisterId,
                AddedAt = DateTimeOffset.UtcNow
            });

        // Act
        await _orchestrator.FinalizeAsync(finalizeRequest);

        // Assert — the submitted genesis payload must be a ControlTransactionPayload, not a bare
        // RegisterControlRecord. Deserialising as ControlTransactionPayload must yield a populated
        // Roster (matching the Owner attestation we fed in) and Operation must be null (genesis
        // has no producing governance operation).
        capturedSubmission.Should().NotBeNull("FinalizeAsync should submit a genesis transaction");

        var payloadJson = capturedSubmission!.Payload.GetRawText();
        var payload = JsonSerializer.Deserialize<ControlTransactionPayload>(payloadJson, new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        });

        payload.Should().NotBeNull();
        payload!.Version.Should().Be(1);
        payload.Operation.Should().BeNull("genesis has no producing operation");
        payload.Roster.Should().NotBeNull();
        payload.Roster.Attestations.Should().HaveCount(1, "the initiate request had exactly one Owner");
        payload.Roster.Attestations[0].Role.Should().Be(RegisterRole.Owner);
        payload.Roster.Attestations[0].Subject.Should().Be("did:sorcha:w:wallet-001");
    }

    /// <summary>
    /// Round-trip pin: feed the genesis transaction the orchestrator submitted into a real
    /// <see cref="GovernanceRosterService"/> backed by an in-memory mock repository, and assert
    /// <c>GetCurrentRosterAsync</c> projects a non-empty roster including the Owner. This is the
    /// exact path <c>GET /api/registers/{id}/governance/roster</c> takes — the projection is what
    /// the F142 PublishGate consumes.
    /// </summary>
    [Fact]
    public async Task FinalizeAsync_GenesisPayload_RoundTripsThroughGovernanceRosterService()
    {
        // Arrange
        var initiateRequest = new InitiateRegisterCreationRequest
        {
            Name = "Round-Trip Register",
            Owners = new List<OwnerInfo>
            {
                new() { UserId = "user-001", WalletId = "wallet-001" }
            }
        };

        _mockHashProvider
            .Setup(h => h.ComputeHash(It.IsAny<byte[]>(), HashType.SHA256))
            .Returns(new byte[32]);

        var initiateResponse = await _orchestrator.InitiateAsync(initiateRequest);

        var signedAttestations = initiateResponse.AttestationsToSign.Select(a => new SignedAttestation
        {
            AttestationData = a.AttestationData,
            PublicKey = Convert.ToBase64String(new byte[32]),
            Signature = Convert.ToBase64String(new byte[64]),
            Algorithm = SignatureAlgorithm.ED25519
        }).ToList();

        var finalizeRequest = new FinalizeRegisterCreationRequest
        {
            RegisterId = initiateResponse.RegisterId,
            Nonce = initiateResponse.Nonce,
            SignedAttestations = signedAttestations
        };

        _mockCryptoModule
            .Setup(c => c.VerifyAsync(
                It.IsAny<byte[]>(), It.IsAny<byte[]>(), It.IsAny<byte>(),
                It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(CryptoStatus.Success);

        _mockRegisterManager
            .Setup(m => m.CreateRegisterAsync(
                It.IsAny<string>(), It.IsAny<bool>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<RegisterPurpose>(), It.IsAny<RegisterSyncState?>(),
                It.IsAny<RegisterControlRecord?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register
            {
                Id = initiateResponse.RegisterId,
                Name = "Round-Trip Register",
                CreatedAt = DateTime.UtcNow
            });

        TransactionSubmission? capturedSubmission = null;
        _mockValidatorClient
            .Setup(v => v.SubmitTransactionAsync(
                It.IsAny<TransactionSubmission>(),
                It.IsAny<CancellationToken>()))
            .Callback<TransactionSubmission, CancellationToken>((s, _) => capturedSubmission = s)
            .ReturnsAsync(new TransactionSubmissionResult
            {
                Success = true,
                TransactionId = "tx-genesis",
                RegisterId = initiateResponse.RegisterId,
                AddedAt = DateTimeOffset.UtcNow
            });

        // Act — finalize to drive the genesis-tx build
        await _orchestrator.FinalizeAsync(finalizeRequest);

        // Rebuild the on-the-wire TransactionModel from the captured submission, then drive it
        // through GovernanceRosterService exactly as the real Register Service would.
        capturedSubmission.Should().NotBeNull();
        var canonicalPayloadJson = capturedSubmission!.Payload.GetRawText();
        var payloadBytes = System.Text.Encoding.UTF8.GetBytes(canonicalPayloadJson);
        var base64UrlPayload = System.Buffers.Text.Base64Url.EncodeToString(payloadBytes);

        var genesisTxModel = new TransactionModel
        {
            TxId = capturedSubmission.TransactionId,
            MetaData = new TransactionMetaData
            {
                RegisterId = initiateResponse.RegisterId,
                TransactionType = TransactionType.Control
            },
            Payloads = [new PayloadModel { Data = base64UrlPayload }]
        };

        var repositoryMock = new Mock<Sorcha.Register.Core.Storage.IRegisterRepository>();
        repositoryMock
            .Setup(r => r.GetTransactionsAsync(initiateResponse.RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { genesisTxModel }.AsQueryable());
        // The roster service now reads control txs via the pushed-down GetTransactionsByTypeAsync.
        repositoryMock
            .Setup(r => r.GetTransactionsByTypeAsync(
                initiateResponse.RegisterId,
                Sorcha.Register.Models.Enums.TransactionType.Control,
                It.IsAny<Sorcha.Register.Models.Enums.TransactionSort>(),
                It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new[] { genesisTxModel }
                .Where(t => t.MetaData is not null && t.MetaData.TransactionType == Sorcha.Register.Models.Enums.TransactionType.Control)
                .OrderBy(t => t.DocketNumber ?? 0)
                .ToList());

        var rosterLogger = new Mock<ILogger<Sorcha.Register.Core.Services.GovernanceRosterService>>();
        var rosterService = new Sorcha.Register.Core.Services.GovernanceRosterService(
            repositoryMock.Object, rosterLogger.Object);

        // Act — drive the same projection the /governance/roster endpoint hits
        var roster = await rosterService.GetCurrentRosterAsync(initiateResponse.RegisterId);

        // Assert — roster is non-null AND non-empty (the bug pre-fix: members == 0 here)
        roster.Should().NotBeNull("GovernanceRosterService must project the genesis payload");
        roster!.ControlRecord.Attestations.Should().NotBeEmpty(
            "the Owner attestation must round-trip from genesis-tx → ControlTransactionPayload → projected roster");
        roster.ControlRecord.Attestations.Should().HaveCount(1);
        roster.ControlRecord.Attestations[0].Role.Should().Be(RegisterRole.Owner);
        roster.ControlRecord.Attestations[0].Subject.Should().Be("did:sorcha:w:wallet-001");
        roster.LastControlTxId.Should().Be(capturedSubmission.TransactionId);
    }

    #endregion
}
