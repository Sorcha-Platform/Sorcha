// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.ServiceClients.Participant;
using Sorcha.ServiceClients.Wallet;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Register.Models;
using Sorcha.ServiceClients.Validator;
using Sorcha.Blueprint.Engine.Interfaces;
using Sorcha.Blueprint.Service.Models;
using Sorcha.Blueprint.Service.Models.Requests;
using Sorcha.Blueprint.Service.Services.Implementation;
using Sorcha.Blueprint.Service.Services.Interfaces;
using Sorcha.Blueprint.Service.Storage;
using Sorcha.Cryptography.Enums;
using Sorcha.TransactionHandler.Encryption;
using Sorcha.TransactionHandler.Encryption.Models;
using Sorcha.Blueprint.Service.Services;
using BlueprintModel = Sorcha.Blueprint.Models.Blueprint;
using ActionModel = Sorcha.Blueprint.Models.Action;
using ParticipantModel = Sorcha.Blueprint.Models.Participant;
using RouteModel = Sorcha.Blueprint.Models.Route;

namespace Sorcha.Blueprint.Service.Tests.Services;

/// <summary>
/// Tests for US4: Public key resolution from register with external key override.
/// Validates T036: register-published keys, external precedence, mixed sources,
/// revoked participant error, and not-found warning/skip behavior.
/// </summary>
public class PublicKeyResolutionTests
{
    private readonly Mock<IActionResolverService> _mockActionResolver;
    private readonly Mock<IStateReconstructionService> _mockStateReconstruction;
    private readonly Mock<ITransactionBuilderService> _mockTransactionBuilder;
    private readonly Mock<IRegisterServiceClient> _mockRegisterClient;
    private readonly Mock<IValidatorServiceClient> _mockValidatorClient;
    private readonly Mock<IWalletServiceClient> _mockWalletClient;
    private readonly Mock<IParticipantServiceClient> _mockParticipantClient;
    private readonly Mock<INotificationService> _mockNotificationService;
    private readonly Mock<IInstanceStore> _mockInstanceStore;
    private readonly Mock<IActionStore> _mockActionStore;
    private readonly Mock<IExecutionEngine> _mockExecutionEngine;
    private readonly Mock<ILogger<ActionExecutionService>> _mockLogger;
    private readonly Mock<IEncryptionPipelineService> _mockEncryptionPipeline;

    public PublicKeyResolutionTests()
    {
        _mockActionResolver = new Mock<IActionResolverService>();
        _mockStateReconstruction = new Mock<IStateReconstructionService>();
        _mockTransactionBuilder = new Mock<ITransactionBuilderService>();
        _mockRegisterClient = new Mock<IRegisterServiceClient>();
        // SEC-016 PR 9: these tests wrap to CLASSICAL recipient keys, which the default policy now
        // refuses (design §3.4). They run on a register that opts in; the refusal itself is tested in
        // EnvelopeEncryptionEndToEndTests.
        _mockRegisterClient.Setup(x => x.GetCryptoPolicyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.CryptoPolicy { AllowClassicalKeyWrap = true });
        _mockValidatorClient = new Mock<IValidatorServiceClient>();
        _mockWalletClient = new Mock<IWalletServiceClient>();
        _mockParticipantClient = new Mock<IParticipantServiceClient>();
        _mockNotificationService = new Mock<INotificationService>();
        _mockInstanceStore = new Mock<IInstanceStore>();
        _mockActionStore = new Mock<IActionStore>();
        _mockExecutionEngine = new Mock<IExecutionEngine>();
        _mockLogger = new Mock<ILogger<ActionExecutionService>>();
        _mockEncryptionPipeline = new Mock<IEncryptionPipelineService>();

        // Default: no idempotency collision
        _mockActionStore.Setup(s => s.GetByIdempotencyKeyAsync(It.IsAny<string>()))
            .ReturnsAsync((string?)null);
    }

    private ActionExecutionService CreateService(IStatusListManager? statusListManager = null)
    {
        return new ActionExecutionService(
            _mockActionResolver.Object,
            _mockStateReconstruction.Object,
            _mockTransactionBuilder.Object,
            _mockRegisterClient.Object,
            _mockValidatorClient.Object,
            _mockWalletClient.Object,
            _mockParticipantClient.Object,
            _mockNotificationService.Object,
            _mockInstanceStore.Object,
            _mockActionStore.Object,
            _mockExecutionEngine.Object,
            _mockLogger.Object,
            new ConfigurationBuilder().Build(),
            credentialVerifier: null,
            confirmationOptions: null,
            statusListManager: statusListManager,
            encryptionPipeline: _mockEncryptionPipeline.Object);
    }

    #region T036: Public Key Resolution Tests

    [Fact]
    public async Task ResolveRecipientKeys_RegisterPublishedKeys_ResolvedWithRegisterSource()
    {
        // Arrange
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var registerId = "register-1";
        // A real address/key pair: a register-resolved signing key must encode to its wallet (PR 8 review B).
        var (walletAddress, publicKeyBytes) = Sorcha.Blueprint.Service.Tests.Helpers.RealWalletKeys.Ed25519();
        var publicKeyBase64 = Convert.ToBase64String(publicKeyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = walletAddress,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1"
            }
            // No ExternalRecipientKeys — resolution must come from register
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = walletAddress });
        var blueprint = CreateTestBlueprint(walletAddress);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // Mock register batch resolution returning the wallet's public key
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId,
                It.Is<BatchPublicKeyRequest>(r => r.WalletAddresses.Contains(walletAddress)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [walletAddress] = new PublicKeyResolution
                    {
                        ParticipantId = "participant-1",
                        ParticipantName = "Test Participant",
                        WalletAddress = walletAddress,
                        PublicKey = publicKeyBase64,
                        Algorithm = "ED25519",
                        Status = "active"
                    }
                },
                NotFound = [],
                Revoked = []
            });

        // Capture the DisclosureGroup[] passed to encryption pipeline to verify RecipientInfo
        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(
                It.IsAny<DisclosureGroup[]>(),
                It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(walletAddress)));

        // Act
        var result = await service.ExecuteAsync(instanceId, actionId, request, "test-token");

        // Assert
        result.Should().NotBeNull();
        capturedGroups.Should().NotBeNull();
        capturedGroups!.Length.Should().BeGreaterThan(0);

        var recipient = capturedGroups.SelectMany(g => g.Recipients).FirstOrDefault(r => r.WalletAddress == walletAddress);
        recipient.Should().NotBeNull();
        recipient!.Source.Should().Be(KeySource.Register);
        recipient.Algorithm.Should().Be(WalletNetworks.ED25519);
        recipient.PublicKey.Should().BeEquivalentTo(publicKeyBytes);
    }

    [Fact]
    public async Task ResolveRecipientKeys_AnExternalKey_IsUsed_ForAWalletWithNoResolvableEntry()
    {
        // Arrange
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var registerId = "register-1";
        var walletAddress = "wallet-recipient";

        var externalKeyBytes = new byte[32];
        new Random(99).NextBytes(externalKeyBytes);
        var externalKeyBase64 = Convert.ToBase64String(externalKeyBytes);

        var registerKeyBytes = new byte[32];
        new Random(77).NextBytes(registerKeyBytes);
        var registerKeyBase64 = Convert.ToBase64String(registerKeyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = walletAddress,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1"
            },
            // External key provided — should take precedence
            ExternalRecipientKeys = new Dictionary<string, ExternalKeyInfo>
            {
                [walletAddress] = new ExternalKeyInfo
                {
                    PublicKey = externalKeyBase64,
                    Algorithm = "ED25519"
                }
            }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = walletAddress });
        var blueprint = CreateTestBlueprint(walletAddress);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // SEC-016 PR 9 review: the wallet is looked up too; it has no record, so the external key is used.
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId,
                It.IsAny<BatchPublicKeyRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>(),
                NotFound = [walletAddress],
                Revoked = []
            });

        // Capture the DisclosureGroup[] passed to encryption pipeline
        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(
                It.IsAny<DisclosureGroup[]>(),
                It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(walletAddress)));

        // Act
        var result = await service.ExecuteAsync(instanceId, actionId, request, "test-token");

        // Assert
        result.Should().NotBeNull();
        capturedGroups.Should().NotBeNull();

        var recipient = capturedGroups!.SelectMany(g => g.Recipients).FirstOrDefault(r => r.WalletAddress == walletAddress);
        recipient.Should().NotBeNull();
        recipient!.Source.Should().Be(KeySource.External);
        recipient.PublicKey.Should().BeEquivalentTo(externalKeyBytes);

    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ResolveRecipientKeys_AnExternalKeyForAWalletTheRegisterResolves_MustBeThatKey(bool same)
    {
        // SEC-016 PR 9 review: an external key no longer overrides a verified key. The same key is
        // accepted (the register's verified recipient is used); a different one refuses the submission.
        var service = CreateService();
        const string instanceId = "test-instance";
        const string registerId = "register-1";
        var (wallet, walletKey) = Sorcha.Blueprint.Service.Tests.Helpers.RealWalletKeys.Ed25519();
        var otherKey = new byte[32];
        new Random(5).NextBytes(otherKey);

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = wallet });
        var blueprint = CreateTestBlueprint(wallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(registerId, It.IsAny<BatchPublicKeyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [wallet] = new PublicKeyResolution
                    {
                        ParticipantId = "p", ParticipantName = "P", WalletAddress = wallet,
                        PublicKey = Convert.ToBase64String(walletKey), Algorithm = "ED25519", Status = "active"
                    }
                }
            });
        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(wallet)));

        var act = () => service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = wallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" },
            ExternalRecipientKeys = new Dictionary<string, ExternalKeyInfo>
            {
                [wallet] = new ExternalKeyInfo { PublicKey = Convert.ToBase64String(same ? walletKey : otherKey), Algorithm = "ED25519" }
            }
        }, "test-token");

        if (same)
        {
            await act.Should().NotThrowAsync();
            capturedGroups!.SelectMany(g => g.Recipients).Single(r => r.WalletAddress == wallet)
                .Source.Should().Be(KeySource.Register, "the verified key is the one used");
        }
        else
        {
            (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
                .Contain("is not the key that wallet's published participant record");
            capturedGroups.Should().BeNull("nothing is wrapped");
        }
    }

    [Fact]
    public async Task ResolveRecipientKeys_MixedSources_BothResolvedCorrectly()
    {
        // Arrange
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var registerId = "register-1";
        var externalWallet = "wallet-external";
        var (registerWallet, registerKeyBytes) = Sorcha.Blueprint.Service.Tests.Helpers.RealWalletKeys.Ed25519();

        var externalKeyBytes = new byte[32];
        new Random(11).NextBytes(externalKeyBytes);
        var externalKeyBase64 = Convert.ToBase64String(externalKeyBytes);


        var registerKeyBase64 = Convert.ToBase64String(registerKeyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = externalWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1"
            },
            // Only external wallet has a key; register wallet must come from register
            ExternalRecipientKeys = new Dictionary<string, ExternalKeyInfo>
            {
                [externalWallet] = new ExternalKeyInfo
                {
                    PublicKey = externalKeyBase64,
                    Algorithm = "ED25519"
                }
            }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string>
            {
                ["applicant"] = externalWallet,
                ["reviewer"] = registerWallet
            });
        var blueprint = CreateTestBlueprintTwoParticipants(externalWallet, registerWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosureTwoWallets(blueprint, action, externalWallet, registerWallet);
        SetupFullTransactionFlow(instance);

        // Register returns key only for registerWallet
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId,
                // SEC-016 PR 9 review: an externally keyed wallet is now ALSO sent for resolution (a
                // verified key must not be overridden by a supplied one); it comes back not-found.
                It.Is<BatchPublicKeyRequest>(r => r.WalletAddresses.Contains(registerWallet)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [registerWallet] = new PublicKeyResolution
                    {
                        ParticipantId = "participant-2",
                        ParticipantName = "Register Participant",
                        WalletAddress = registerWallet,
                        PublicKey = registerKeyBase64,
                        Algorithm = "ED25519",
                        Status = "active"
                    }
                },
                NotFound = [externalWallet],
                Revoked = []
            });

        // Capture the DisclosureGroup[] passed to encryption pipeline
        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(
                It.IsAny<DisclosureGroup[]>(),
                It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(externalWallet, registerWallet)));

        // Act
        var result = await service.ExecuteAsync(instanceId, actionId, request, "test-token");

        // Assert
        result.Should().NotBeNull();
        capturedGroups.Should().NotBeNull();

        var allRecipients = capturedGroups!.SelectMany(g => g.Recipients).ToList();
        allRecipients.Should().HaveCount(2);

        var externalRecipient = allRecipients.First(r => r.WalletAddress == externalWallet);
        externalRecipient.Source.Should().Be(KeySource.External);
        externalRecipient.PublicKey.Should().BeEquivalentTo(externalKeyBytes);

        var registerRecipient = allRecipients.First(r => r.WalletAddress == registerWallet);
        registerRecipient.Source.Should().Be(KeySource.Register);
        registerRecipient.PublicKey.Should().BeEquivalentTo(registerKeyBytes);
    }

    [Fact]
    public async Task ResolveRecipientKeys_RevokedParticipant_FailsWithClearError()
    {
        // Arrange
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var registerId = "register-1";
        var revokedWallet = "wallet-revoked";

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = revokedWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1"
            }
            // No external keys — must resolve from register
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = revokedWallet });
        var blueprint = CreateTestBlueprint(revokedWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // Register returns the wallet as revoked
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId,
                It.Is<BatchPublicKeyRequest>(r => r.WalletAddresses.Contains(revokedWallet)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>(),
                NotFound = [],
                Revoked = [revokedWallet]
            });

        // Act & Assert
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(instanceId, actionId, request, "test-token"));

        ex.Message.Should().Contain("revoked", because: "error should clearly indicate revocation");
        ex.Message.Should().Contain(revokedWallet, because: "error should identify the revoked wallet");
    }

    [Fact]
    public async Task ResolveRecipientKeys_NotFoundWithoutExternal_RefusesTheWholeSubmission()
    {
        // CHANGED by #1581 (Stuart's ruling, 2026-09-17). This test used to assert that a recipient whose
        // key could not be resolved was dropped and the submission proceeded for everyone else. Two things
        // were wrong with that: a participant silently received nothing, and when NO recipient resolved the
        // encryption step was skipped entirely and the payload was written to an encrypted register in
        // PLAINTEXT (confirmed live in cold-start run #4). An encrypted register now refuses a payload it
        // cannot encrypt for every intended recipient.
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var registerId = "register-1";
        var knownWallet = "wallet-known";
        var unknownWallet = "wallet-unknown";

        var knownKeyBytes = new byte[32];
        new Random(55).NextBytes(knownKeyBytes);
        var knownKeyBase64 = Convert.ToBase64String(knownKeyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = knownWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1"
            }
            // No external keys — both wallets must resolve from register
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string>
            {
                ["applicant"] = knownWallet,
                ["reviewer"] = unknownWallet
            });
        var blueprint = CreateTestBlueprintTwoParticipants(knownWallet, unknownWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosureTwoWallets(blueprint, action, knownWallet, unknownWallet);
        SetupFullTransactionFlow(instance);

        // One resolves, one does not.
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId,
                It.IsAny<BatchPublicKeyRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [knownWallet] = new PublicKeyResolution
                    {
                        ParticipantId = "participant-1",
                        ParticipantName = "Known Participant",
                        WalletAddress = knownWallet,
                        PublicKey = knownKeyBase64,
                        Algorithm = "ED25519",
                        Status = "active"
                    }
                },
                NotFound = [unknownWallet],
                Revoked = []
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(instanceId, actionId, request, "test-token"));

        ex.Message.Should().Contain(unknownWallet, because: "the caller must be told which recipient has no key");
        ex.Message.Should().Contain("participant record", because: "the message must say how to fix it");

        // Nothing partial was written: no encryption, no transaction.
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockValidatorClient.Verify(x => x.SubmitTransactionAsync(
            It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Helper Methods

    #region Feature 137 — cross-node credential delivery-key precedence (FR-012 / SC-004)

    [Fact]
    public async Task SorchaLocalWallet_NoPublishedRecord_NoCarriedKey_FailsClosed_IssuesNoCredential()
    {
        // SC-004: when neither a published participant record nor carried keys resolve, the system
        // issues ZERO credentials. With HolderKeySourceField set and no holderKeys in the payload,
        // ExecuteAsync must fail closed before the Wallet Service is ever asked to mint.
        var service = CreateService();
        const string instanceId = "xnode-instance";
        const string registerId = "register-x";
        const string citizenWallet = "ws1qcitizen";

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        // Lets the starting-action prerequisite (blueprint-publish tx confirmation) pass so
        // execution reaches the step-8c credential-issuance precedence check.
        SetupFullTransactionFlow(instance);

        // Register has no published key for the open-participant citizen.
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" } // no holderKeys
        };

        var act = () => service.ExecuteAsync(instanceId, 1, request, "test-token");

        (await act.Should().ThrowAsync<InvalidOperationException>())
            .Which.Message.Should().Contain("VAL_RUNTIME_CRED_004");

        _mockWalletClient.Verify(x => x.IssueCredentialAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never, "fail-closed must issue zero credentials (SC-004)");
    }

    [Fact]
    public async Task SorchaLocalWallet_CarriedKeys_BindCnf_AndInjectDeliveryKey_WhenRegisterMisses()
    {
        // FR-012/FR-014: register misses → the carried holder JWK binds cnf and the carried
        // encryption key is injected so the credential disclosure encrypts to the citizen.
        // SEC-016 PR 9: the carried key is now held to the register rule (the wallet's own bound KEM
        // key), so this uses a REAL wallet and the keys its Wallet Service hands the renderer. It used a
        // random 32-byte "ED25519" key under a made-up address, which is now refused (VAL_RUNTIME_CRED_006).
        var service = CreateService();
        const string instanceId = "xnode-instance-2";
        const string registerId = "register-x2";
        var (citizenWallet, carriedKeys, encKeyBytes) = await RealCitizenAsync();

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);

        JsonElement? capturedHolderJwk = null;
        _mockWalletClient
            .Setup(x => x.IssueCredentialAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(inv => capturedHolderJwk = (JsonElement?)inv.Arguments[13]))
            .ReturnsAsync(new CredentialIssuanceResult
            {
                CredentialId = "urn:uuid:cred-1",
                Type = "AssuredIdentityCredential",
                IssuerDid = citizenWallet,
                SubjectDid = citizenWallet,
                Claims = new Dictionary<string, object>(),
                RawToken = "eyJ.tok.en",
                IssuedAt = DateTimeOffset.UtcNow
            });

        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(citizenWallet)));

        var request = new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1",
                ["holderKeys"] = carriedKeys
            }
        };

        await service.ExecuteAsync(instanceId, 1, request, "test-token");

        // cnf binding: the holder JWK was threaded to the Wallet Service issuance call.
        capturedHolderJwk.Should().NotBeNull("the carried holder JWK must bind the credential cnf (FR-014)");
        capturedHolderJwk!.Value.GetProperty("kty").GetString().Should().Be("EC");

        // delivery key: the carried encryption key was injected so the recipient resolves externally.
        capturedGroups.Should().NotBeNull();
        var recipient = capturedGroups!.SelectMany(g => g.Recipients).FirstOrDefault(r => r.WalletAddress == citizenWallet);
        recipient.Should().NotBeNull();
        recipient!.Source.Should().Be(KeySource.Carried, "a verified carried key is kept apart from sender-supplied external keys");
        recipient.PublicKey.Should().BeEquivalentTo(encKeyBytes);
        recipient.Algorithm.Should().Be(WalletNetworks.ML_KEM_768);
        recipient.KeyVersion.Should().Be(1, "the bound key's version reaches the wrap");
    }

    [Theory]
    [InlineData("substituted")]   // F9: another wallet's KEM key under the victim's binding
    [InlineData("unbound")]       // a KEM key with its binding leaves stripped
    [InlineData("foreign-signing")] // a signing key that is not the recipient's own
    public async Task SorchaLocalWallet_ACarriedKeyThatIsNotTheRecipientsOwn_IsRefused_AndIssuesNothing(string attack)
    {
        // SEC-016 design §3.2: "F137 carried keys must carry the same statement, or they are refused."
        var service = CreateService();
        const string instanceId = "xnode-instance-attack";
        const string registerId = "register-xa";
        var (citizenWallet, carriedKeys, _) = await RealCitizenAsync();
        var (attackerWallet, attackerKeys, _) = await RealCitizenAsync();

        switch (attack)
        {
            case "substituted":
                carriedKeys["encryptionPublicKey"] = attackerKeys["encryptionPublicKey"];
                break;
            case "unbound":
                foreach (var leaf in Sorcha.Blueprint.Models.HolderKeySchemaExtension.CarriedBindingLeafNames)
                    carriedKeys.Remove(leaf);
                break;
            case "foreign-signing":
                var attacker = (await _walletRepository.GetByAddressAsync(attackerWallet))!;
                carriedKeys["encryptionPublicKey"] = attacker.PublicKey!;
                carriedKeys["algorithm"] = "ED25519";
                break;
        }

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);

        var act = () => service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1", ["holderKeys"] = carriedKeys }
        }, "test-token");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("VAL_RUNTIME_CRED_006");
        _mockWalletClient.Verify(x => x.IssueCredentialAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never, "a credential is never minted for a recipient it cannot be delivered to safely");
    }

    [Fact]
    public async Task SorchaLocalWallet_ALegacyCarriedSigningKey_ThatIsTheRecipientsOwn_StillResolves()
    {
        // A wallet with no envelope key (P-256 / KMS) carries its own signing key. It is the wallet's
        // own (it encodes to the address), so it resolves here; whether a CLASSICAL wrap may be made is
        // the register's policy (PR 9d), not this check.
        var service = CreateService();
        const string instanceId = "xnode-instance-legacy";
        const string registerId = "register-xl";
        var (citizenWallet, carriedKeys, _) = await RealCitizenAsync();
        var citizen = (await _walletRepository.GetByAddressAsync(citizenWallet))!;
        foreach (var leaf in Sorcha.Blueprint.Models.HolderKeySchemaExtension.CarriedBindingLeafNames)
            carriedKeys.Remove(leaf);
        carriedKeys["encryptionPublicKey"] = citizen.PublicKey!;
        carriedKeys["algorithm"] = "ED25519";

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);
        _mockWalletClient
            .Setup(x => x.IssueCredentialAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CredentialIssuanceResult
            {
                CredentialId = "urn:uuid:cred-l", Type = "AssuredIdentityCredential", IssuerDid = citizenWallet,
                SubjectDid = citizenWallet, Claims = new Dictionary<string, object>(), RawToken = "eyJ.tok.en", IssuedAt = DateTimeOffset.UtcNow
            });
        DisclosureGroup[]? capturedGroups = null;
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()))
            .Callback<DisclosureGroup[], CancellationToken>((groups, _) => capturedGroups = groups)
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(citizenWallet)));

        await service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1", ["holderKeys"] = carriedKeys }
        }, "test-token");

        var recipient = capturedGroups!.SelectMany(g => g.Recipients).Single(r => r.WalletAddress == citizenWallet);
        recipient.Source.Should().Be(KeySource.Carried);
        recipient.Algorithm.Should().Be(WalletNetworks.ED25519);
        recipient.KeyVersion.Should().BeNull();
    }

    [Fact]
    public async Task SorchaLocalWallet_AClassicalCarriedKey_OnTheDefaultPolicy_IsRefusedBeforeAnythingIsMinted()
    {
        // SEC-016 PR 9: the wrap policy is decided BEFORE minting (VAL_RUNTIME_CRED_007), so the default
        // policy never leaves an issued-but-undeliverable credential behind.
        _mockRegisterClient.Setup(x => x.GetCryptoPolicyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.CryptoPolicy { AllowClassicalKeyWrap = false });
        var service = CreateService();
        const string instanceId = "xnode-instance-default";
        const string registerId = "register-xd";
        var (citizenWallet, carriedKeys, _) = await RealCitizenAsync();
        var citizen = (await _walletRepository.GetByAddressAsync(citizenWallet))!;
        foreach (var leaf in Sorcha.Blueprint.Models.HolderKeySchemaExtension.CarriedBindingLeafNames)
            carriedKeys.Remove(leaf);
        carriedKeys["encryptionPublicKey"] = citizen.PublicKey!;
        carriedKeys["algorithm"] = "ED25519";

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);

        var act = () => service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1", ["holderKeys"] = carriedKeys }
        }, "test-token");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("VAL_RUNTIME_CRED_007").And.Contain("does not allow classical key wrapping");
        _mockWalletClient.Verify(x => x.IssueCredentialAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never, "nothing is minted for a delivery the policy will refuse");
    }

    [Fact]
    public async Task SorchaLocalWallet_AnExternalKeyThatDiffersFromTheVerifiedCarriedKey_IsRefused()
    {
        // SEC-016 PR 9 review: a sender-supplied key cannot override the recipient's verified carried key.
        var service = CreateService();
        const string instanceId = "xnode-instance-override";
        const string registerId = "register-xo";
        var (citizenWallet, carriedKeys, _) = await RealCitizenAsync();
        var (_, attackerKeys, _) = await RealCitizenAsync();

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);
        _mockWalletClient
            .Setup(x => x.IssueCredentialAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CredentialIssuanceResult
            {
                CredentialId = "urn:uuid:cred-o", Type = "AssuredIdentityCredential", IssuerDid = citizenWallet,
                SubjectDid = citizenWallet, Claims = new Dictionary<string, object>(), RawToken = "eyJ.tok.en", IssuedAt = DateTimeOffset.UtcNow
            });

        var act = () => service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1", ["holderKeys"] = carriedKeys },
            ExternalRecipientKeys = new Dictionary<string, ExternalKeyInfo>
            {
                [citizenWallet] = new ExternalKeyInfo { PublicKey = (string)attackerKeys["encryptionPublicKey"], Algorithm = "ML-KEM-768" }
            }
        }, "test-token");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*is not the key that wallet's published participant record*");
    }

    [Theory]
    [InlineData(true, "unbound-published")]   // F137: a published ML-KEM key with no binding
    [InlineData(false, "unbound-published")]  // non-F137 path, same key
    [InlineData(false, "nothing")]            // non-F137 path: no delivery key at all
    public async Task SorchaLocalWallet_AnUndeliverableRecipient_IsRefusedBeforeAnythingIsMinted(bool f137, string published)
    {
        // SEC-016 PR 9 review: VAL_RUNTIME_CRED_007 verifies the published key's binding (not just its
        // algorithm), and applies to the non-F137 SorchaLocalWallet path too.
        var service = CreateService();
        const string instanceId = "xnode-instance-premint";
        const string registerId = "register-pm";
        var (citizenWallet, carriedKeys, kemPublicKey) = await RealCitizenAsync();

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        if (!f137)
            action.CredentialIssuanceConfig!.HolderKeySourceField = null;
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(published == "nothing"
                ? null
                : new PublicKeyResolution
                {
                    ParticipantId = "p", ParticipantName = "P", WalletAddress = citizenWallet,
                    PublicKey = Convert.ToBase64String(kemPublicKey), Algorithm = "ML-KEM-768", Status = "active"
                    // no KeyVersion / Binding: not bound
                });

        var act = () => service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = f137
                ? new Dictionary<string, object> { ["field1"] = "value1", ["holderKeys"] = carriedKeys }
                : new Dictionary<string, object> { ["field1"] = "value1" }
        }, "test-token");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("VAL_RUNTIME_CRED_007");
        _mockWalletClient.Verify(x => x.IssueCredentialAsync(
            It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
            It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
            It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task SorchaLocalWallet_NonF137_ABoundPublishedKey_PassesThePreMintCheck_AndMints()
    {
        var service = CreateService();
        const string instanceId = "xnode-instance-bound";
        const string registerId = "register-pb";
        var (citizenWallet, carriedKeys, kemPublicKey) = await RealCitizenAsync();
        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        action.CredentialIssuanceConfig!.HolderKeySourceField = null;
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PublicKeyResolution
            {
                ParticipantId = "p", ParticipantName = "P", WalletAddress = citizenWallet,
                PublicKey = Convert.ToBase64String(kemPublicKey), Algorithm = "ML-KEM-768", Status = "active",
                KeyVersion = 1, Binding = (string)carriedKeys["binding"],
                SigningPublicKey = (string)carriedKeys["signingPublicKey"], SigningAlgorithm = (string)carriedKeys["signingAlgorithm"]
            });
        var minted = false;
        _mockWalletClient
            .Setup(x => x.IssueCredentialAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(_ => minted = true))
            .ReturnsAsync(new CredentialIssuanceResult
            {
                CredentialId = "urn:uuid:cred-b", Type = "AssuredIdentityCredential", IssuerDid = citizenWallet,
                SubjectDid = citizenWallet, Claims = new Dictionary<string, object>(), RawToken = "eyJ.tok.en", IssuedAt = DateTimeOffset.UtcNow
            });

        try
        {
            await service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
            {
                BlueprintId = blueprint.Id, ActionId = "1", SenderWallet = citizenWallet, RegisterAddress = registerId,
                PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
            }, "test-token");
        }
        catch (InvalidOperationException ex) when (!ex.Message.Contains("VAL_RUNTIME_CRED_007"))
        {
            // Later steps (batch resolution, encryption) are not set up here; only the pre-mint gate matters.
        }

        minted.Should().BeTrue("a bound published key passes the pre-mint check");
    }

    private readonly Sorcha.Wallet.Core.Repositories.Implementation.InMemoryWalletRepository _walletRepository = new();

    /// <summary>
    /// A real ED25519 wallet and the carried leaves a renderer writes from its holder-keys answer: the
    /// bound ML-KEM-768 envelope key with its key-binding statement (SEC-016 PR 9).
    /// </summary>
    private async Task<(string Address, Dictionary<string, object> CarriedKeys, byte[] KemPublicKey)> RealCitizenAsync()
    {
        var crypto = new Sorcha.Cryptography.Core.CryptoModule();
        var kms = new Sorcha.Wallet.Core.Services.Implementation.KeyManagementService(
            new Sorcha.Wallet.Core.Encryption.Providers.LocalEncryptionProvider(Mock.Of<ILogger<Sorcha.Wallet.Core.Encryption.Providers.LocalEncryptionProvider>>()),
            crypto, new Sorcha.Cryptography.Utilities.WalletUtilities(), Mock.Of<ILogger<Sorcha.Wallet.Core.Services.Implementation.KeyManagementService>>());
        var manager = new Sorcha.Wallet.Core.Services.Implementation.WalletManager(
            kms,
            new Sorcha.Wallet.Core.Services.Implementation.TransactionService(crypto, new Sorcha.Cryptography.Core.HashProvider(), Mock.Of<ILogger<Sorcha.Wallet.Core.Services.Implementation.TransactionService>>()),
            new Sorcha.Wallet.Core.Services.Implementation.DelegationService(_walletRepository, Mock.Of<ILogger<Sorcha.Wallet.Core.Services.Implementation.DelegationService>>()),
            _walletRepository,
            new Sorcha.Wallet.Core.Events.Publishers.InMemoryEventPublisher(Mock.Of<ILogger<Sorcha.Wallet.Core.Events.Publishers.InMemoryEventPublisher>>()),
            Mock.Of<ILogger<Sorcha.Wallet.Core.Services.Implementation.WalletManager>>(),
            Mock.Of<Sorcha.Wallet.Core.Services.Interfaces.IRecoveryKeyService>());
        var (wallet, _) = await manager.CreateWalletAsync("citizen", "ED25519", "owner", "tenant", wordCount: 12);
        var kem = (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Single();

        var carried = new Dictionary<string, object>
        {
            ["holderJwk"] = new Dictionary<string, object> { ["kty"] = "EC", ["crv"] = "P-256", ["x"] = "AAA", ["y"] = "BBB" },
            ["encryptionPublicKey"] = kem.PublicKey,
            ["algorithm"] = "ML-KEM-768",
            ["keyVersion"] = kem.KeyVersion,
            ["binding"] = kem.BindingSignature,
            ["signingPublicKey"] = wallet.PublicKey!,
            ["signingAlgorithm"] = wallet.Algorithm
        };
        return (wallet.Address, carried, Convert.FromBase64String(kem.PublicKey));
    }

    [Fact]
    public async Task SorchaLocalWallet_IssuedCredential_CarriesTheIetfViewOfItsStatusEntry()
    {
        // #1759 — issuance forwards the allocation's IETF view so the credential carries the SD-JWT VC's
        // native status mechanism (status.status_list) beside the W3C entry. An unforwarded field
        // compiles, passes every other test, and leaves every credential without it.
        const string ietfUrl = "https://n1.sorcha.dev/api/v1/credentials/ietf-status-lists/L1";
        var statusLists = new Mock<IStatusListManager>();
        statusLists
            .Setup(m => m.AllocateIndexAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string?>(),
                It.IsAny<Guid?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new StatusListAllocation(
                "L1", 9, "https://n1.sorcha.dev/api/v1/credentials/status-lists/L1",
                "L1s", "https://n1.sorcha.dev/api/v1/credentials/status-lists/L1s", ietfUrl));
        var service = CreateService(statusLists.Object);
        const string instanceId = "status-instance";
        const string registerId = "register-s";
        var (citizenWallet, carriedKeys, _) = await RealCitizenAsync(); // SEC-016 PR 9: a real, bound carried key

        var blueprint = CreateSorchaLocalWalletBlueprint(citizenWallet);
        var action = blueprint.Actions!.First(a => a.Id == 1);
        var instance = CreateTestInstance(instanceId, blueprint.Id, registerId,
            new Dictionary<string, string> { ["citizen"] = citizenWallet });
        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeyAsync(registerId, citizenWallet, It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((PublicKeyResolution?)null);

        object?[]? issueArgs = null;
        _mockWalletClient
            .Setup(x => x.IssueCredentialAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Dictionary<string, object>>(),
                It.IsAny<string>(), It.IsAny<string?>(), It.IsAny<List<string>?>(), It.IsAny<string?>(),
                It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<bool>(),
                It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<JsonElement?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .Callback(new InvocationAction(inv => issueArgs = inv.Arguments.ToArray()))
            .ReturnsAsync(new CredentialIssuanceResult
            {
                CredentialId = "urn:uuid:cred-s",
                Type = "AssuredIdentityCredential",
                IssuerDid = citizenWallet,
                SubjectDid = citizenWallet,
                Claims = new Dictionary<string, object>(),
                RawToken = "eyJ.tok.en",
                IssuedAt = DateTimeOffset.UtcNow
            });
        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(citizenWallet)));

        await service.ExecuteAsync(instanceId, 1, new ActionSubmissionRequest
        {
            BlueprintId = blueprint.Id,
            ActionId = "1",
            SenderWallet = citizenWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object>
            {
                ["field1"] = "value1",
                ["holderKeys"] = carriedKeys
            }
        }, "test-token");

        issueArgs.Should().NotBeNull("a credential must have been issued");
        issueArgs![8].Should().Be(9, "both shapes address the allocated entry");
        issueArgs[19].Should().Be(ietfUrl);
    }

    private static BlueprintModel CreateSorchaLocalWalletBlueprint(string citizenWallet)
    {
        return new BlueprintModel
        {
            Id = "blueprint-xnode",
            Title = "Cross-node Assured Identity",
            Participants =
            [
                // Open participant: walletAddress null in the published blueprint, late-bound at runtime.
                new ParticipantModel { Id = "citizen", Name = "Citizen", WalletAddress = null }
            ],
            Actions =
            [
                new ActionModel
                {
                    Id = 1,
                    Title = "Issue Assured Identity",
                    Sender = "citizen",
                    IsStartingAction = true,
                    CredentialIssuanceConfig = new Sorcha.Blueprint.Models.Credentials.CredentialIssuanceConfig
                    {
                        CredentialType = "AssuredIdentityCredential",
                        TargetAudience = Sorcha.Blueprint.Models.Credentials.TargetAudience.SorchaLocalWallet,
                        RecipientParticipantId = "citizen",
                        HolderKeySourceField = "/holderKeys/holderJwk",
                        ClaimMappings = [new Sorcha.Blueprint.Models.Credentials.ClaimMapping { ClaimName = "field1", SourceField = "/field1" }]
                    },
                    Routes = [new RouteModel { NextActionIds = [] }]
                }
            ]
        };
    }

    #endregion

    private void SetupCommonMocks(string instanceId, Instance instance, BlueprintModel blueprint, ActionModel action)
    {
        _mockInstanceStore
            .Setup(x => x.GetAsync(instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(instance);

        _mockActionResolver
            .Setup(x => x.GetBlueprintAsync(instance.BlueprintId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(blueprint);

        _mockActionResolver
            .Setup(x => x.GetActionDefinition(blueprint, action.Id.ToString()))
            .Returns(action);

        _mockStateReconstruction
            .Setup(x => x.ReconstructAsync(
                blueprint,
                instanceId,
                action.Id,
                instance.RegisterId,
                It.IsAny<string>(),
                instance.ParticipantWallets,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccumulatedState());

        _mockExecutionEngine
            .Setup(x => x.ValidateAsync(
                It.IsAny<Dictionary<string, object>>(),
                action,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Blueprint.Engine.Models.ValidationResult.Valid());

        _mockExecutionEngine
            .Setup(x => x.ApplyCalculationsAsync(
                It.IsAny<Dictionary<string, object>>(),
                action,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, object>());
    }

    private void SetupRoutingAndDisclosure(BlueprintModel blueprint, ActionModel action)
    {
        _mockExecutionEngine
            .Setup(x => x.DetermineRoutingWithMappingAsync(
                blueprint,
                action,
                It.IsAny<Dictionary<string, object>>(),
                It.IsAny<System.Text.Json.Nodes.JsonObject?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Blueprint.Engine.Models.RoutingResult.Complete());

        _mockExecutionEngine
            .Setup(x => x.ApplyDisclosures(It.IsAny<Dictionary<string, object>>(), action))
            .Returns(new List<Sorcha.Blueprint.Engine.Models.DisclosureResult>());
    }

    private void SetupRoutingAndDisclosureTwoWallets(BlueprintModel blueprint, ActionModel action,
        string wallet1, string wallet2)
    {
        _mockExecutionEngine
            .Setup(x => x.DetermineRoutingWithMappingAsync(
                blueprint,
                action,
                It.IsAny<Dictionary<string, object>>(),
                It.IsAny<System.Text.Json.Nodes.JsonObject?>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Blueprint.Engine.Models.RoutingResult.Complete());

        // Return disclosure results for both wallets (using ParticipantId which maps to wallet via participantWallets)
        _mockExecutionEngine
            .Setup(x => x.ApplyDisclosures(It.IsAny<Dictionary<string, object>>(), action))
            .Returns(new List<Sorcha.Blueprint.Engine.Models.DisclosureResult>
            {
                Sorcha.Blueprint.Engine.Models.DisclosureResult.Create(
                    participantId: "applicant",
                    disclosedData: new Dictionary<string, object> { ["field1"] = "value1" }),
                Sorcha.Blueprint.Engine.Models.DisclosureResult.Create(
                    participantId: "reviewer",
                    disclosedData: new Dictionary<string, object> { ["field1"] = "value1" })
            });
    }

    private void SetupFullTransactionFlow(Instance instance)
    {
        _mockWalletClient
            .Setup(x => x.SignTransactionAsync(
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult
            {
                Signature = new byte[64],
                PublicKey = new byte[32],
                SignedBy = "wallet-sender",
                Algorithm = "ED25519"
            });

        _mockValidatorClient
            .Setup(x => x.SubmitTransactionAsync(
                It.IsAny<TransactionSubmission>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionSubmissionResult
            {
                Success = true,
                TransactionId = "abc123def456abc123def456abc123def456abc123def456abc123def456abc12345"
            });

        _mockRegisterClient
            .Setup(x => x.GetTransactionAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.TransactionModel
            {
                TxId = "abc123def456abc123def456abc123def456abc123def456abc123def456abc12345",
                DocketNumber = 1
            });

        _mockInstanceStore
            .Setup(x => x.UpdateAsync(
                It.IsAny<Instance>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((Instance inst, CancellationToken _) => inst);
    }

    private static Instance CreateTestInstance(string instanceId, string blueprintId, string registerId,
        Dictionary<string, string> participantWallets)
    {
        return new Instance
        {
            Id = instanceId,
            BlueprintId = blueprintId,
            BlueprintDefinitionTxId = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", // Feature 195: an instance must carry its definition pin, or execution has nothing to resolve or chain from
            BlueprintVersion = 1,
            RegisterId = registerId,
            TenantId = "test-tenant",
            State = InstanceState.Active,
            CurrentActionIds = [1],
            ParticipantWallets = participantWallets
        };
    }

    private static BlueprintModel CreateTestBlueprint(string senderWallet)
    {
        return new BlueprintModel
        {
            Id = "blueprint-1",
            Title = "Test Blueprint",
            Participants =
            [
                new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = senderWallet }
            ],
            Actions =
            [
                new ActionModel
                {
                    Id = 1,
                    Title = "Submit Application",
                    Sender = "applicant",
                    IsStartingAction = true,
                    Routes =
                    [
                        new RouteModel { NextActionIds = [2] }
                    ]
                },
                new ActionModel
                {
                    Id = 2,
                    Title = "Review Application",
                    Sender = "applicant"
                }
            ]
        };
    }

    private static BlueprintModel CreateTestBlueprintTwoParticipants(string wallet1, string wallet2)
    {
        return new BlueprintModel
        {
            Id = "blueprint-1",
            Title = "Test Blueprint",
            Participants =
            [
                new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = wallet1 },
                new ParticipantModel { Id = "reviewer", Name = "Reviewer", WalletAddress = wallet2 }
            ],
            Actions =
            [
                new ActionModel
                {
                    Id = 1,
                    Title = "Submit Application",
                    Sender = "applicant",
                    IsStartingAction = true,
                    Routes =
                    [
                        new RouteModel { NextActionIds = [2] }
                    ]
                },
                new ActionModel
                {
                    Id = 2,
                    Title = "Review Application",
                    Sender = "reviewer"
                }
            ]
        };
    }

    private static EncryptedPayloadGroup[] CreateTestEncryptedGroups(params string[] walletAddresses)
    {
        var wrappedKeys = walletAddresses.Select(w => new WrappedKey
        {
            WalletAddress = w,
            EncryptedKey = new byte[48],
            Algorithm = WalletNetworks.ED25519
        }).ToArray();

        return
        [
            new EncryptedPayloadGroup
            {
                GroupId = "test-group-id",
                Ciphertext = new byte[64],
                Nonce = new byte[12],
                EncryptionAlgorithm = EncryptionType.AES_GCM,
                WrappedKeys = wrappedKeys
            }
        ];
    }

    #endregion
}
