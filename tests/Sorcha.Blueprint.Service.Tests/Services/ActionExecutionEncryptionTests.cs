// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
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
using BlueprintModel = Sorcha.Blueprint.Models.Blueprint;
using ActionModel = Sorcha.Blueprint.Models.Action;
using ParticipantModel = Sorcha.Blueprint.Models.Participant;
using RouteModel = Sorcha.Blueprint.Models.Route;

namespace Sorcha.Blueprint.Service.Tests.Services;

/// <summary>
/// Tests for recipient key resolution in <see cref="ActionExecutionService"/>.
/// Validates instance binding key resolution, register-published participant key
/// resolution via batch API, revoked participant atomic failure, and mixed-source
/// key resolution (bindings + register).
/// </summary>
public class ActionExecutionEncryptionTests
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

    public ActionExecutionEncryptionTests()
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

        // Default: register returns empty batch response
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                It.IsAny<string>(),
                It.IsAny<BatchPublicKeyRequest>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>(),
                NotFound = [],
                Revoked = []
            });
    }

    private ActionExecutionService CreateService()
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
            statusListManager: null,
            encryptionPipeline: _mockEncryptionPipeline.Object);
    }

    #region Instance binding key resolution

    [Fact]
    public async Task ExecuteAsync_InstanceBindingKeys_ResolvedFromExternalKeysCorrectly()
    {
        // Arrange
        var service = CreateService();
        var instanceId = "test-instance";
        var actionId = 1;
        var walletAddress = "wallet-applicant";
        var publicKeyBytes = new byte[32];
        new Random(42).NextBytes(publicKeyBytes);
        var publicKeyBase64 = Convert.ToBase64String(publicKeyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = walletAddress,
            RegisterAddress = "register-1",
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" },
            ExternalRecipientKeys = new Dictionary<string, ExternalKeyInfo>
            {
                [walletAddress] = new ExternalKeyInfo
                {
                    PublicKey = publicKeyBase64,
                    Algorithm = "ED25519"
                }
            }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", "register-1",
            new Dictionary<string, string> { ["applicant"] = walletAddress });
        var blueprint = CreateTestBlueprint(walletAddress);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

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
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(),
            It.IsAny<CancellationToken>()),
            Times.Once);

        capturedGroups.Should().NotBeNull();
        var recipient = capturedGroups!.SelectMany(g => g.Recipients)
            .FirstOrDefault(r => r.WalletAddress == walletAddress);
        recipient.Should().NotBeNull();
        recipient!.Source.Should().Be(KeySource.External);
        recipient.PublicKey.Should().BeEquivalentTo(publicKeyBytes);
    }

    #endregion

    #region Register published participant keys via ResolvePublicKeysBatchAsync

    [Fact]
    public async Task ExecuteAsync_RegisterPublishedKeys_ResolvedViaBatchApi()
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
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
            // No ExternalRecipientKeys — must come from register
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = walletAddress });
        var blueprint = CreateTestBlueprint(walletAddress);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // Register returns the wallet's public key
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

        // Verify batch API was called
        _mockRegisterClient.Verify(x => x.ResolvePublicKeysBatchAsync(
            registerId,
            It.Is<BatchPublicKeyRequest>(r => r.WalletAddresses.Contains(walletAddress)),
            It.IsAny<CancellationToken>()),
            Times.Once);

        capturedGroups.Should().NotBeNull();
        var recipient = capturedGroups!.SelectMany(g => g.Recipients)
            .FirstOrDefault(r => r.WalletAddress == walletAddress);
        recipient.Should().NotBeNull();
        recipient!.Source.Should().Be(KeySource.Register);
        recipient.PublicKey.Should().BeEquivalentTo(publicKeyBytes);
        recipient.Algorithm.Should().Be(WalletNetworks.ED25519);
    }

    #endregion

    #region Revoked participant causes atomic failure

    [Fact]
    public async Task ExecuteAsync_RevokedParticipant_ThrowsInvalidOperationException()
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
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = revokedWallet });
        var blueprint = CreateTestBlueprint(revokedWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // Register returns revoked wallet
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

        ex.Message.Should().Contain("revoked");
        ex.Message.Should().Contain(revokedWallet);

        // Encryption pipeline should NOT be called when revoked participant detected
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(),
            It.IsAny<CancellationToken>()),
            Times.Never);
    }

    #endregion

    #region #1581 — an encrypted register must never fall back to plaintext

    [Fact]
    public async Task ExecuteAsync_EncryptedRegisterAndNoKeyForARecipient_RefusesAndSubmitsNothing()
    {
        // #1581, confirmed live in cold-start run #4: the unresolvable recipient was logged and dropped,
        // which left NO recipients, which skipped encryption entirely — and the action was written to a
        // devMode=false register in PLAINTEXT, silently.
        var service = CreateService();
        const string instanceId = "test-instance";
        const int actionId = 1;
        const string registerId = "register-1";
        const string senderWallet = "wallet-sender";

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = senderWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = senderWallet });
        var blueprint = CreateTestBlueprint(senderWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // The register holds no published record for the recipient: nothing resolves.
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId, It.IsAny<BatchPublicKeyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>(),
                NotFound = [senderWallet],
                Revoked = []
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(instanceId, actionId, request, "test-token"));

        ex.Message.Should().Contain("encrypted").And.Contain(senderWallet);
        ex.Message.Should().Contain("participant record", "the message must say what is missing");

        // Nothing reached the ledger: no signing, no validator submission, no plaintext transaction.
        _mockValidatorClient.Verify(x => x.SubmitTransactionAsync(
            It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_EncryptedRegisterAndKeyLookupReturnsEmpty_RefusesAndSubmitsNothing()
    {
        // #1581, second path (SEC-016 research F7). RegisterServiceClient.ResolvePublicKeysBatchAsync
        // swallows a non-2xx status or HttpRequestException and returns an EMPTY response. A wallet that is
        // in none of Resolved / NotFound / Revoked was never classified as unresolved, so the fail-closed
        // check did not fire, recipients was empty, encryption was skipped, and the payload took the
        // legacy plaintext path on a devMode=false register. A failed lookup is not "no recipients".
        var service = CreateService();
        const string instanceId = "test-instance";
        const int actionId = 1;
        const string registerId = "register-1";
        const string senderWallet = "wallet-sender";

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = senderWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string> { ["applicant"] = senderWallet });
        var blueprint = CreateTestBlueprint(senderWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosure(blueprint, action);
        SetupFullTransactionFlow(instance);

        // What the client hands back when the Register Service is down or answers 5xx.
        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId, It.IsAny<BatchPublicKeyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>(),
                NotFound = [],
                Revoked = []
            });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(instanceId, actionId, request, "test-token"));

        ex.Message.Should().Contain("encrypted").And.Contain(senderWallet);

        _mockValidatorClient.Verify(x => x.SubmitTransactionAsync(
            It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockWalletClient.Verify(x => x.SignTransactionAsync(
            It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<bool>(),
            It.IsAny<CancellationToken>()), Times.Never);
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_EncryptedRegisterAndKeyLookupOmitsAWallet_RefusesAndSubmitsNothing()
    {
        // #1581 / F7, partial response: one of two wallets comes back Resolved and the other is absent from
        // every list. It used to be dropped silently — the submission proceeded and that participant
        // received nothing. An unclassified wallet counts as unresolved.
        var service = CreateService();
        const string instanceId = "test-instance";
        const int actionId = 1;
        const string registerId = "register-1";
        const string resolvedWallet = "wallet-resolved";
        const string missingWallet = "wallet-missing";

        var keyBytes = new byte[32];
        new Random(33).NextBytes(keyBytes);

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = resolvedWallet,
            RegisterAddress = registerId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" }
        };

        var instance = CreateTestInstance(instanceId, "blueprint-1", registerId,
            new Dictionary<string, string>
            {
                ["applicant"] = resolvedWallet,
                ["reviewer"] = missingWallet
            });
        var blueprint = CreateTestBlueprintTwoParticipants(resolvedWallet, missingWallet);
        var action = blueprint.Actions!.First(a => a.Id == actionId);

        SetupCommonMocks(instanceId, instance, blueprint, action);
        SetupRoutingAndDisclosureTwoWallets(blueprint, action, resolvedWallet, missingWallet);
        SetupFullTransactionFlow(instance);

        _mockRegisterClient
            .Setup(x => x.ResolvePublicKeysBatchAsync(
                registerId, It.IsAny<BatchPublicKeyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [resolvedWallet] = new PublicKeyResolution
                    {
                        ParticipantId = "participant-1",
                        ParticipantName = "Applicant",
                        WalletAddress = resolvedWallet,
                        PublicKey = Convert.ToBase64String(keyBytes),
                        Algorithm = "ED25519",
                        Status = "active"
                    }
                },
                NotFound = [],
                Revoked = []
            });

        _mockEncryptionPipeline
            .Setup(x => x.EncryptDisclosedPayloadsAsync(
                It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(EncryptionResult.Succeeded(CreateTestEncryptedGroups(resolvedWallet)));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExecuteAsync(instanceId, actionId, request, "test-token"));

        ex.Message.Should().Contain("encrypted").And.Contain(missingWallet);

        _mockValidatorClient.Verify(x => x.SubmitTransactionAsync(
            It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        _mockEncryptionPipeline.Verify(x => x.EncryptDisclosedPayloadsAsync(
            It.IsAny<DisclosureGroup[]>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    #endregion

    #region Mixed sources (external bindings + register)

    [Fact]
    public async Task ExecuteAsync_MixedKeysSources_BothResolvedCorrectly()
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
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" },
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

        // Register returns key only for registerWallet (external wallet excluded from batch)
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

    #endregion

    #region Helper Methods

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
                SignedBy = "wallet-applicant",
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
