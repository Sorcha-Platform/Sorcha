// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Sorcha.Blueprint.Engine.Interfaces;
using Sorcha.Blueprint.Service.Models;
using Sorcha.Blueprint.Service.Models.Requests;
using Sorcha.Blueprint.Service.Services.Implementation;
using Sorcha.Blueprint.Service.Services.Interfaces;
using Sorcha.Blueprint.Service.Storage;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;
using Sorcha.Cryptography.Utilities;
using Sorcha.ServiceClients.Participant;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Register.Models;
using Sorcha.ServiceClients.Validator;
using Sorcha.ServiceClients.Wallet;
using Sorcha.TransactionHandler.Encryption;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using BlueprintModel = Sorcha.Blueprint.Models.Blueprint;
using ActionModel = Sorcha.Blueprint.Models.Action;
using ParticipantModel = Sorcha.Blueprint.Models.Participant;
using RouteModel = Sorcha.Blueprint.Models.Route;

namespace Sorcha.Blueprint.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 8: encrypt through the REAL <see cref="ActionExecutionService"/> and the REAL
/// <see cref="EncryptionPipelineService"/>, then decrypt the sealed bytes through the REAL Wallet
/// <see cref="WalletManager"/> decrypt path, routed by the algorithm the wrap records.
/// </summary>
/// <remarks>
/// Only the transport is mocked (validator submit, register lookup, sender signing). The recipient
/// wallet, its slot-110 key, the wrap, the serialized transaction and the unwrap are all real, so the
/// test fails if any seam between them disagrees: the algorithm spelling the pipeline records, the
/// key the Blueprint Service wraps to, or the key the Wallet Service opens with.
/// </remarks>
public class EnvelopeEncryptionEndToEndTests
{
    private const string InstanceId = "e2e-instance";
    private const string RegisterId = "register-e2e";

    private readonly Mock<IActionResolverService> _actionResolver = new();
    private readonly Mock<IStateReconstructionService> _stateReconstruction = new();
    private readonly Mock<ITransactionBuilderService> _transactionBuilder = new();
    private readonly Mock<IRegisterServiceClient> _registerClient = new();
    private readonly Mock<IValidatorServiceClient> _validatorClient = new();
    private readonly Mock<IWalletServiceClient> _walletClient = new();
    private readonly Mock<IInstanceStore> _instanceStore = new();
    private readonly Mock<IActionStore> _actionStore = new();
    private readonly Mock<IExecutionEngine> _executionEngine = new();

    private readonly InMemoryWalletRepository _walletRepository = new();
    private readonly WalletManager _walletManager;

    public EnvelopeEncryptionEndToEndTests()
    {
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(Mock.Of<ILogger<LocalEncryptionProvider>>()),
            crypto, new WalletUtilities(), Mock.Of<ILogger<KeyManagementService>>());
        _walletManager = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), Mock.Of<ILogger<TransactionService>>()),
            new DelegationService(_walletRepository, Mock.Of<ILogger<DelegationService>>()),
            _walletRepository,
            new InMemoryEventPublisher(Mock.Of<ILogger<InMemoryEventPublisher>>()),
            Mock.Of<ILogger<WalletManager>>(),
            Mock.Of<IRecoveryKeyService>());

        _actionStore.Setup(s => s.GetByIdempotencyKeyAsync(It.IsAny<string>())).ReturnsAsync((string?)null);
    }

    private ActionExecutionService CreateService() => new(
        _actionResolver.Object,
        _stateReconstruction.Object,
        _transactionBuilder.Object,
        _registerClient.Object,
        _validatorClient.Object,
        _walletClient.Object,
        Mock.Of<IParticipantServiceClient>(),
        Mock.Of<INotificationService>(),
        _instanceStore.Object,
        _actionStore.Object,
        _executionEngine.Object,
        Mock.Of<ILogger<ActionExecutionService>>(),
        new ConfigurationBuilder().Build(),
        credentialVerifier: null,
        confirmationOptions: null,
        statusListManager: null,
        encryptionPipeline: new EncryptionPipelineService(
            new SymmetricCrypto(), new CryptoModule(), NullLogger<EncryptionPipelineService>.Instance));

    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    public async Task AKemKeyFromTheRegister_IsWrappedTo_AndTheWalletServiceOpensTheSealedPayload(string walletAlgorithm)
    {
        var (wallet, _) = await _walletManager.CreateWalletAsync("recipient", walletAlgorithm, "owner-1", "tenant-1", wordCount: 12);
        var kem = (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Single();

        // What the Register returns for a v2 participant record: the ENCRYPTION key, canonical spelling,
        // with the binding statement the sender verifies (PR 8b).
        var submission = await SubmitAsync(wallet.Address, kem.PublicKey, "ML-KEM-768",
            Bound(wallet, kem.BindingSignature));

        var wrappedKey = SingleWrappedKey(submission);
        wrappedKey.GetProperty("algorithm").GetString().Should().Be("ML_KEM_768",
            "the pipeline records the enum name; the Wallet Service must accept that ledger spelling");
        wrappedKey.GetProperty("wrapVersion").GetInt32().Should().Be(2, "SEC-016 PR 9: every new KEM wrap is v2");
        wrappedKey.GetProperty("keyVersion").GetInt32().Should().Be(1, "the bound key's version is recorded");

        var disclosed = await OpenAsync(submission, wrappedKey, wallet.Address);
        disclosed.GetProperty("field1").GetString().Should().Be("value1");
    }

    [Fact]
    public async Task AV2Wrap_IsBoundToItsGroup_AndDoesNotOpenAsV1()
    {
        // Research F10 through the real services: the sealed v2 wrap opens only with the group id the
        // envelope records; a reader that ignored the recorded wrap version (the v1 path) cannot open it.
        var (wallet, _) = await _walletManager.CreateWalletAsync("recipient", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var kem = (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Single();
        var submission = await SubmitAsync(wallet.Address, kem.PublicKey, "ML-KEM-768", Bound(wallet, kem.BindingSignature));
        var wrappedKey = SingleWrappedKey(submission);
        var encryptedKey = Convert.FromBase64String(wrappedKey.GetProperty("encryptedKey").GetString()!);

        var anotherGroup = () => _walletManager.DecryptPayloadAsync(
            wallet.Address, encryptedKey, "ML_KEM_768", keyVersion: 1, wrapVersion: 2, groupId: new string('0', 64),
            recordedWalletAddress: wallet.Address);
        await anotherGroup.Should().ThrowAsync<InvalidOperationException>("the wrap is bound to its own group");

        var asV1 = () => _walletManager.DecryptPayloadAsync(wallet.Address, encryptedKey, "ML_KEM_768", keyVersion: 1);
        await asV1.Should().ThrowAsync<InvalidOperationException>("a v2 wrap is not the v1 construction");
    }

    [Fact]
    public async Task ALegacyEd25519SigningKey_IsStillWrappedTo_OnARegisterThatOptsIn_AndStillOpens()
    {
        // FR-006: a v1 participant record publishes the Ed25519 signing key, which is wrapped to via the
        // X25519 conversion and opened with the wallet's own key. SEC-016 PR 9: only on a register whose
        // policy opts in (AllowClassicalKeyWrap); this test previously ran on the default policy.
        OptInToClassicalKeyWrap();
        var (wallet, _) = await _walletManager.CreateWalletAsync("legacy", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var submission = await SubmitAsync(wallet.Address, wallet.PublicKey!, "ED25519");

        var wrappedKey = SingleWrappedKey(submission);
        wrappedKey.GetProperty("algorithm").GetString().Should().Be("ED25519");
        wrappedKey.TryGetProperty("wrapVersion", out _).Should().BeFalse("a v1 wrap keeps its exact shape");
        wrappedKey.TryGetProperty("keyVersion", out _).Should().BeFalse();
        var disclosed = await OpenAsync(submission, wrappedKey, wallet.Address);
        disclosed.GetProperty("field1").GetString().Should().Be("value1");
    }

    // ---- SEC-016 PR 9, design §3.4: refusal, not downgrade ----

    [Fact]
    public async Task AClassicalRecipientKey_IsRefusedByDefault_NamingTheRecipient_AndNothingIsSubmitted()
    {
        // The recipient's own Ed25519 key (it encodes to the address, so it IS theirs), but no bound
        // KEM key: under the default policy it is never wrapped to classically, and never in plaintext.
        var (wallet, _) = await _walletManager.CreateWalletAsync("legacy", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => SubmitAsync(wallet.Address, wallet.PublicKey!, "ED25519");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(wallet.Address).And.Contain("does not allow classical key wrapping").And.Contain("Nothing was submitted");
        _validatorClient.Verify(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AP256Recipient_IsRefusedByDefault_WithTheP256Reason()
    {
        // Requirement 7: a P-256 wallet holds no envelope key, so it can only be wrapped to classically.
        var (wallet, _) = await _walletManager.CreateWalletAsync("p256", "NISTP256", "owner-1", "tenant-1", wordCount: 12);
        (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Should().BeEmpty("P-256 cannot bind a KEM key");

        var act = () => SubmitAsync(wallet.Address, wallet.PublicKey!, "NISTP256");

        (await act.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain(Sorcha.Cryptography.Utilities.KeyWrapEligibility.P256HasNoEnvelopeKey(wallet.Address));
        _validatorClient.Verify(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task APolicyThatCannotBeRead_IsTheStrictestReading()
    {
        // Fail closed: an unreadable policy never opts a register in to classical wrapping.
        _registerClient.Setup(x => x.GetCryptoPolicyAsync(RegisterId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("register unavailable"));
        var (wallet, _) = await _walletManager.CreateWalletAsync("legacy", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => SubmitAsync(wallet.Address, wallet.PublicKey!, "ED25519");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not allow classical key wrapping*");
    }

    [Fact]
    public async Task AClassicalExternalKey_IsRefusedByDefault()
    {
        // Sender-supplied keys are unbound by design, but the wrap policy still applies to them.
        var (wallet, _) = await _walletManager.CreateWalletAsync("legacy", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => SubmitAsync(wallet.Address, wallet.PublicKey!, "ED25519",
            externalKey: new ExternalKeyInfo { PublicKey = wallet.PublicKey!, Algorithm = "ED25519" });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*does not allow classical key wrapping*");
    }

    [Fact]
    public async Task AKemRecipient_IsWrappedTo_OnARegisterThatOptsIn_Too()
    {
        // Opting in admits classical keys; it never demotes a recipient who has a bound KEM key.
        OptInToClassicalKeyWrap();
        var (wallet, _) = await _walletManager.CreateWalletAsync("recipient", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var kem = (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Single();

        var submission = await SubmitAsync(wallet.Address, kem.PublicKey, "ML-KEM-768", Bound(wallet, kem.BindingSignature));

        SingleWrappedKey(submission).GetProperty("wrapVersion").GetInt32().Should().Be(2);
    }

    private void OptInToClassicalKeyWrap() =>
        _registerClient.Setup(x => x.GetCryptoPolicyAsync(RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.CryptoPolicy { AllowClassicalKeyWrap = true });

    [Fact]
    public async Task AnMlDsaSigningKeyFromTheRegister_IsNeverWrappedTo_AndNothingIsSubmitted()
    {
        // A signing-only key (ML-DSA-65) cannot wrap. It must be treated as unresolved, so the #1581
        // refusal fires, rather than being "skipped" into a plaintext write.
        var (wallet, _) = await _walletManager.CreateWalletAsync("pqc", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);

        var act = () => SubmitAsync(wallet.Address, wallet.PublicKey!, "ML-DSA-65");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no encryption key could be resolved*",
            "a signing-only key is unresolved at key resolution, before any wrap is attempted");
        _validatorClient.Verify(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASubstitutedKemKey_UnderTheVictimsBinding_IsNeverWrappedTo()
    {
        // SEC-016 F9 at the sender: a resolver that hands back somebody else's KEM key with the victim's
        // binding. The sender re-verifies, so the key is unresolved and the #1581 refusal fires.
        var (victim, _) = await _walletManager.CreateWalletAsync("victim", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var (attacker, _) = await _walletManager.CreateWalletAsync("attacker", "ED25519", "owner-2", "tenant-1", wordCount: 12);
        var victimKem = (await _walletRepository.GetEncryptionKeysAsync(victim.Address)).Single();
        var attackerKem = (await _walletRepository.GetEncryptionKeysAsync(attacker.Address)).Single();

        var act = () => SubmitAsync(victim.Address, attackerKem.PublicKey, "ML-KEM-768", Bound(victim, victimKem.BindingSignature));

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no encryption key could be resolved*");
        _validatorClient.Verify(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ASigningKeyThatIsNotTheRecipientsOwn_IsNeverWrappedTo_EvenOnARegisterThatOptsIn()
    {
        // Review finding B at the sender: the resolver answers the victim's wallet with the ATTACKER's
        // Ed25519 key (a v1 answer). It does not encode to the victim's address, so it is unresolved.
        // SEC-016 PR 9: on a register that opts in to classical wrapping, this check is what applies.
        OptInToClassicalKeyWrap();
        var (victim, _) = await _walletManager.CreateWalletAsync("victim", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var (attacker, _) = await _walletManager.CreateWalletAsync("attacker", "ED25519", "owner-2", "tenant-1", wordCount: 12);

        var act = () => SubmitAsync(victim.Address, attacker.PublicKey!, "ED25519");

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no encryption key could be resolved*");
        _validatorClient.Verify(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AKemKeyWithNoBinding_IsNeverWrappedTo()
    {
        var (wallet, _) = await _walletManager.CreateWalletAsync("unbound", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var kem = (await _walletRepository.GetEncryptionKeysAsync(wallet.Address)).Single();

        var act = () => SubmitAsync(wallet.Address, kem.PublicKey, "ML-KEM-768", binding: null);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no encryption key could be resolved*");
    }

    private static (int KeyVersion, string Binding, string SigningPublicKey, string SigningAlgorithm) Bound(
        Sorcha.Wallet.Core.Domain.Entities.Wallet wallet, string bindingSignature) =>
        (1, bindingSignature, wallet.PublicKey!, wallet.Algorithm);

    private static JsonElement SingleWrappedKey(TransactionSubmission submission)
    {
        submission.Payload.GetProperty("contentEncoding").GetString().Should().Be("encrypted");
        var groups = submission.Payload.GetProperty("encryptedPayloads");
        groups.GetArrayLength().Should().Be(1);
        var wrapped = groups[0].GetProperty("wrappedKeys");
        wrapped.GetArrayLength().Should().Be(1);
        return wrapped[0];
    }

    /// <summary>What a reader does: unwrap through the Wallet Service with the recorded algorithm, then decrypt the group.</summary>
    private async Task<JsonElement> OpenAsync(TransactionSubmission submission, JsonElement wrappedKey, string walletAddress)
    {
        wrappedKey.GetProperty("walletAddress").GetString().Should().Be(walletAddress);
        var group = submission.Payload.GetProperty("encryptedPayloads")[0];

        var payloadKey = await _walletManager.DecryptPayloadAsync(
            walletAddress,
            Convert.FromBase64String(wrappedKey.GetProperty("encryptedKey").GetString()!),
            wrappedKey.GetProperty("algorithm").GetString(),
            wrappedKey.TryGetProperty("keyVersion", out var kv) ? kv.GetInt32() : null,
            wrappedKey.TryGetProperty("wrapVersion", out var wv) ? wv.GetInt32() : null,
            group.GetProperty("groupId").GetString(),
            recordedWalletAddress: wrappedKey.GetProperty("walletAddress").GetString());

        using var cipher = new SymmetricCiphertext
        {
            Data = Convert.FromBase64String(group.GetProperty("ciphertext").GetString()!),
            Key = payloadKey,
            IV = Convert.FromBase64String(group.GetProperty("nonce").GetString()!),
            Type = EncryptionType.XCHACHA20_POLY1305,
        };
        var plaintext = await new SymmetricCrypto().DecryptAsync(cipher);
        plaintext.IsSuccess.Should().BeTrue(plaintext.ErrorMessage);
        return JsonSerializer.Deserialize<JsonElement>(plaintext.Value!);
    }

    private async Task<TransactionSubmission> SubmitAsync(
        string walletAddress, string resolvedKey, string resolvedAlgorithm,
        (int KeyVersion, string Binding, string SigningPublicKey, string SigningAlgorithm)? binding = null,
        ExternalKeyInfo? externalKey = null)
    {
        var instance = new Instance
        {
            Id = InstanceId,
            BlueprintId = "blueprint-1",
            BlueprintDefinitionTxId = new string('a', 64),
            BlueprintVersion = 1,
            RegisterId = RegisterId,
            TenantId = "test-tenant",
            State = InstanceState.Active,
            CurrentActionIds = [1],
            ParticipantWallets = new Dictionary<string, string> { ["applicant"] = walletAddress }
        };
        var blueprint = new BlueprintModel
        {
            Id = "blueprint-1",
            Title = "E2E",
            Participants = [new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = walletAddress }],
            Actions =
            [
                new ActionModel { Id = 1, Title = "Submit", Sender = "applicant", IsStartingAction = true, Routes = [new RouteModel { NextActionIds = [2] }] },
                new ActionModel { Id = 2, Title = "Review", Sender = "applicant" }
            ]
        };
        var action = blueprint.Actions!.First(a => a.Id == 1);

        _instanceStore.Setup(x => x.GetAsync(InstanceId, It.IsAny<CancellationToken>())).ReturnsAsync(instance);
        _instanceStore.Setup(x => x.UpdateAsync(It.IsAny<Instance>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((Instance i, CancellationToken _) => i);
        _actionResolver.Setup(x => x.GetBlueprintAsync(instance.BlueprintId, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(blueprint);
        _actionResolver.Setup(x => x.GetActionDefinition(blueprint, "1")).Returns(action);
        _stateReconstruction.Setup(x => x.ReconstructAsync(blueprint, InstanceId, 1, RegisterId, It.IsAny<string>(),
                instance.ParticipantWallets, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AccumulatedState());
        _executionEngine.Setup(x => x.ValidateAsync(It.IsAny<Dictionary<string, object>>(), action, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Blueprint.Engine.Models.ValidationResult.Valid());
        _executionEngine.Setup(x => x.ApplyCalculationsAsync(It.IsAny<Dictionary<string, object>>(), action, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<string, object>());
        _executionEngine.Setup(x => x.DetermineRoutingWithMappingAsync(blueprint, action, It.IsAny<Dictionary<string, object>>(),
                It.IsAny<System.Text.Json.Nodes.JsonObject?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Blueprint.Engine.Models.RoutingResult.Complete());
        _executionEngine.Setup(x => x.ApplyDisclosures(It.IsAny<Dictionary<string, object>>(), action))
            .Returns(new List<Sorcha.Blueprint.Engine.Models.DisclosureResult>
            {
                Sorcha.Blueprint.Engine.Models.DisclosureResult.Create(
                    participantId: "applicant",
                    disclosedData: new Dictionary<string, object> { ["field1"] = "value1" })
            });

        _registerClient.Setup(x => x.ResolvePublicKeysBatchAsync(RegisterId, It.IsAny<BatchPublicKeyRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new BatchPublicKeyResponse
            {
                Resolved = new Dictionary<string, PublicKeyResolution>
                {
                    [walletAddress] = new PublicKeyResolution
                    {
                        ParticipantId = "participant-1",
                        ParticipantName = "Applicant",
                        WalletAddress = walletAddress,
                        PublicKey = resolvedKey,
                        Algorithm = resolvedAlgorithm,
                        Status = "active",
                        KeyVersion = binding?.KeyVersion,
                        Binding = binding?.Binding,
                        SigningPublicKey = binding?.SigningPublicKey,
                        SigningAlgorithm = binding?.SigningAlgorithm
                    }
                }
            });
        _registerClient.Setup(x => x.GetTransactionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.TransactionModel { TxId = new string('b', 64), DocketNumber = 1 });

        _walletClient.Setup(x => x.SignTransactionAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult { Signature = new byte[64], PublicKey = new byte[32], SignedBy = walletAddress, Algorithm = "ED25519" });

        TransactionSubmission? captured = null;
        _validatorClient.Setup(x => x.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()))
            .Callback<TransactionSubmission, CancellationToken>((s, _) => captured = s)
            .ReturnsAsync(new TransactionSubmissionResult { Success = true, TransactionId = new string('b', 64) });

        var request = new ActionSubmissionRequest
        {
            BlueprintId = "blueprint-1",
            ActionId = "1",
            SenderWallet = walletAddress,
            RegisterAddress = RegisterId,
            PayloadData = new Dictionary<string, object> { ["field1"] = "value1" },
            ExternalRecipientKeys = externalKey is null
                ? null
                : new Dictionary<string, ExternalKeyInfo> { [walletAddress] = externalKey }
        };

        await CreateService().ExecuteAsync(InstanceId, 1, request, "test-token");

        captured.Should().NotBeNull("the action must have been submitted");
        return captured!;
    }
}
