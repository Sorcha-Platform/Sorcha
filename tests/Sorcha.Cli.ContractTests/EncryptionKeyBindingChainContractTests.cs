// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Service.Services;
using Sorcha.ServiceClients.Register;
using Sorcha.ServiceClients.Validator;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Tenant.Service.Services;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Sorcha.Wallet.Contracts.Models;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using ValidatorTransaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Cli.ContractTests;

/// <summary>
/// SEC-016 PR 8b, design §3.2: the encryption-key binding across every service that touches it, each
/// running its PRODUCTION code. The Wallet derives and binds the key; the Tenant publishes a v2
/// participant record; the Validator admits or refuses it; the Register indexes it and resolves the
/// key a sender wraps to; the Wallet opens what was wrapped to that key.
/// </summary>
/// <remarks>
/// Only transport is faked: the Tenant's HTTP clients hand back what the real Wallet holds, and the
/// submission the Tenant would have POSTed to the Validator is given to the real Validator engine.
/// The F9-shaped attacks are made on the real bytes the Tenant produced.
/// </remarks>
public class EncryptionKeyBindingChainContractTests
{
    private const string RegisterId = "register-chain";

    private sealed class NoRecoveryKeys : IRecoveryKeyService
    {
        public Task<byte[]> GenerateRecoveryKeyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> WrapRecoveryKeyAsync(byte[] recoveryKey, byte[] recipientPublicKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> UnwrapRecoveryKeyAsync(string encryptedRecoveryKey, byte[] recipientPrivateKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> EncryptMasterKeyAsync(byte[] masterKey, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DecryptMasterKeyAsync(string encryptedBlob, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private readonly InMemoryWalletRepository _walletRepository = new();
    private readonly WalletManager _wallets;
    private readonly EnvelopeKeyCustodian _envelopeKeys;
    private readonly Mock<IWalletServiceClient> _walletClient = new();
    private readonly Mock<IRegisterServiceClient> _tenantRegisterClient = new();
    private readonly Mock<IValidatorServiceClient> _validatorClient = new();
    private readonly ValidationEngine _validator;
    private TransactionSubmission? _submitted;

    public EncryptionKeyBindingChainContractTests()
    {
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(NullLogger<LocalEncryptionProvider>.Instance),
            crypto, new WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        var transactions = new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance);
        _envelopeKeys = new EnvelopeKeyCustodian(kms, _walletRepository);
        _wallets = new WalletManager(
            kms, transactions,
            new DelegationService(_walletRepository, NullLogger<DelegationService>.Instance),
            _walletRepository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            new NoRecoveryKeys(),
            purposeKeyCustodian: new PurposeKeyCustodian(kms, _walletRepository, new WalletServicePurposeKeyPlan()),
            envelopeKeyCustodian: _envelopeKeys);

        // The Tenant's Wallet client returns what GET /{address}/encryption-key returns: the real stored key.
        _walletClient.Setup(w => w.GetEncryptionKeyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(async (string address, CancellationToken ct) =>
            {
                var wallet = await _walletRepository.GetByAddressAsync(address, false, false, false, ct);
                var key = await _envelopeKeys.GetActiveAsync(address, ct);
                return wallet is null || key is null ? null : new WalletEncryptionKeyDto
                {
                    WalletAddress = key.WalletAddress,
                    Algorithm = key.Algorithm,
                    KeyVersion = key.KeyVersion,
                    PublicKey = Convert.ToBase64String(key.PublicKey),
                    SigningAlgorithm = key.BindingSigningAlgorithm,
                    SigningPublicKey = wallet.PublicKey!,
                    Binding = Convert.ToBase64String(key.BindingSignature)
                };
            });
        _walletClient.Setup(w => w.SignTransactionAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(),
                It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletSignResult { Signature = new byte[64], PublicKey = new byte[32], SignedBy = "publisher", Algorithm = "ED25519" });
        _tenantRegisterClient.Setup(r => r.GetControlTransactionsAsync(It.IsAny<string>(), It.IsAny<int>(), It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionPage { Page = 1, PageSize = 1 });
        _validatorClient.Setup(v => v.SubmitTransactionAsync(It.IsAny<TransactionSubmission>(), It.IsAny<CancellationToken>()))
            .Callback<TransactionSubmission, CancellationToken>((s, _) => _submitted = s)
            .ReturnsAsync(new TransactionSubmissionResult { Success = true, TransactionId = "tx", RegisterId = RegisterId, AddedAt = DateTimeOffset.UtcNow });

        _validator = new ValidationEngine(
            Options.Create(new ValidationEngineConfiguration { EnableSchemaValidation = true }),
            Mock.Of<IBlueprintCache>(),
            Mock.Of<IHashProvider>(),
            crypto,
            new WalletUtilities(),
            Mock.Of<IRegisterServiceClient>(),
            Mock.Of<IRightsEnforcementService>(),
            NullLogger<ValidationEngine>.Instance);
    }

    private async Task<Sorcha.Wallet.Core.Domain.Entities.Wallet> NewWalletAsync(string algorithm) =>
        (await _wallets.CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12)).Wallet;

    /// <summary>The real Tenant publish path; returns the payload it submitted.</summary>
    private async Task<JsonElement> PublishAsync(Sorcha.Wallet.Core.Domain.Entities.Wallet wallet)
    {
        var tenant = new ParticipantPublishingService(
            _tenantRegisterClient.Object, _validatorClient.Object, _walletClient.Object,
            NullLogger<ParticipantPublishingService>.Instance);

        await tenant.PublishParticipantAsync(new PublishParticipantRequest
        {
            RegisterId = RegisterId,
            OrganizationName = "Acme",
            ParticipantName = "Applicant",
            SignerWalletAddress = wallet.Address,
            Addresses = [new ParticipantAddressRequest
            {
                WalletAddress = wallet.Address, PublicKey = wallet.PublicKey!, Algorithm = wallet.Algorithm, Primary = true
            }]
        });

        _submitted.Should().NotBeNull();
        return _submitted!.Payload;
    }

    private Task<ValidationEngineResult> ValidateAsync(JsonElement payload) =>
        _validator.ValidateSchemaAsync(new ValidatorTransaction
        {
            TransactionId = new string('c', 64),
            RegisterId = RegisterId,
            Payload = payload,
            PayloadHash = new string('d', 64),
            CreatedAt = DateTimeOffset.UtcNow,
            Signatures = [],
            Metadata = new Dictionary<string, string> { ["Type"] = "Participant" }
        });

    private static Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord? Index(JsonElement payload, string walletAddress)
    {
        var index = new ParticipantIndexService(NullLogger<ParticipantIndexService>.Instance);
        index.IndexParticipant(RegisterId, new string('e', 64), payload, DateTimeOffset.UtcNow);
        return index.GetByAddress(RegisterId, walletAddress);
    }

    private static JsonElement Mutate(JsonElement payload, Action<JsonObject> change)
    {
        var node = JsonNode.Parse(payload.GetRawText())!.AsObject();
        change(node);
        return JsonSerializer.Deserialize<JsonElement>(node.ToJsonString());
    }

    private static JsonObject FirstAddress(JsonObject record) => record["addresses"]![0]!.AsObject();

    // ── The honest chain ──────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    [InlineData("SLH-DSA-128s")]
    public async Task APublishedV2Record_IsAdmitted_Resolved_AndItsKeyOpensWhatWasWrappedToIt(string algorithm)
    {
        var wallet = await NewWalletAsync(algorithm);

        var payload = await PublishAsync(wallet);

        payload.GetProperty("schemaVersion").GetInt32().Should().Be(2);
        var encryption = payload.GetProperty("addresses")[0].GetProperty("encryption");
        encryption.GetProperty("algorithm").GetString().Should().Be("ML-KEM-768");

        var admitted = await ValidateAsync(payload);
        admitted.IsValid.Should().BeTrue(string.Join("; ", admitted.Errors.Select(e => $"{e.Code}: {e.Message}")));

        var resolution = ParticipantKeyResolver.Resolve(Index(payload, wallet.Address)!, wallet.Address, null);
        resolution.Should().NotBeNull();
        resolution!.Algorithm.Should().Be("ML-KEM-768", "a v2 record answers with the ENCRYPTION key, never the signing key");
        resolution.PublicKey.Should().NotBe(wallet.PublicKey);
        resolution.KeyVersion.Should().Be(1);

        var payloadKey = RandomNumberGenerator.GetBytes(32);
        var wrap = await new CryptoModule().EncryptAsync(
            payloadKey, (byte)WalletNetworks.ML_KEM_768, Convert.FromBase64String(resolution.PublicKey));
        (await _wallets.DecryptPayloadAsync(wallet.Address, wrap.Value!, "ML_KEM_768", resolution.KeyVersion))
            .Should().Equal(payloadKey);
    }

    /// <summary>
    /// The Register's index → HTTP → the Tenant's client: serialised and read back with the options
    /// each side really uses (the Register Service configures SorchaJson; RegisterServiceClient reads
    /// with SorchaJson.Options).
    /// </summary>
    private static Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord OverTheWire(
        Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord record)
    {
        var serverOptions = new JsonSerializerOptions();
        Sorcha.Serialization.SorchaJson.Configure(serverOptions);
        var wire = JsonSerializer.Serialize(record, serverOptions);
        return JsonSerializer.Deserialize<Sorcha.ServiceClients.Register.Models.PublishedParticipantRecord>(
            wire, Sorcha.Serialization.SorchaJson.Options)!;
    }

    [Theory]
    [InlineData("ML-DSA-65", true)]
    [InlineData("ED25519", true)]
    [InlineData("NISTP256", false)] // P-256 cannot bind (review finding A): v2 with no encryption block
    public async Task UpdateAndRevoke_OfAPublishedV2Record_AreAdmitted_AndKeepTheirKeys(string algorithm, bool hasKey)
    {
        var wallet = await NewWalletAsync(algorithm);
        if (!hasKey)
        {
            _walletClient.Setup(w => w.GetEncryptionKeyAsync(wallet.Address, It.IsAny<CancellationToken>()))
                .ReturnsAsync((WalletEncryptionKeyDto?)null);
        }

        var published = await PublishAsync(wallet);
        (await ValidateAsync(published)).IsValid.Should().BeTrue();
        var current = OverTheWire(Index(published, wallet.Address)!);
        current.SchemaVersion.Should().Be(2, "the index and the wire carry the schema the record was published under");
        (current.Addresses[0].Encryption is not null).Should().Be(hasKey);
        _tenantRegisterClient.Setup(r => r.GetPublishedParticipantByIdAsync(RegisterId, current.ParticipantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(current);

        var tenant = new ParticipantPublishingService(
            _tenantRegisterClient.Object, _validatorClient.Object, _walletClient.Object,
            NullLogger<ParticipantPublishingService>.Instance);
        var address = new ParticipantAddressRequest
        {
            WalletAddress = wallet.Address, PublicKey = wallet.PublicKey!, Algorithm = wallet.Algorithm, Primary = true
        };

        await tenant.UpdateParticipantAsync(new UpdatePublishedParticipantRequest
        {
            RegisterId = RegisterId, ParticipantId = current.ParticipantId, ParticipantName = "Applicant (renamed)",
            OrganizationName = "Acme", SignerWalletAddress = wallet.Address, Addresses = [address]
        });
        var update = _submitted!.Payload;
        var updateVerdict = await ValidateAsync(update);
        updateVerdict.IsValid.Should().BeTrue(string.Join("; ", updateVerdict.Errors.Select(e => $"{e.Code}: {e.Message}")));
        update.GetProperty("schemaVersion").GetInt32().Should().Be(2);

        await tenant.RevokeParticipantAsync(new RevokeParticipantRequest
        {
            RegisterId = RegisterId, ParticipantId = current.ParticipantId, SignerWalletAddress = wallet.Address
        });
        var revoke = _submitted!.Payload;
        var revokeVerdict = await ValidateAsync(revoke);
        revokeVerdict.IsValid.Should().BeTrue(string.Join("; ", revokeVerdict.Errors.Select(e => $"{e.Code}: {e.Message}")));
        revoke.GetProperty("schemaVersion").GetInt32().Should().Be(2, "a v2 record is revoked as v2, never downgraded");
        revoke.GetProperty("addresses")[0].TryGetProperty("encryption", out var carried).Should().Be(hasKey);
        if (hasKey)
        {
            carried.GetRawText().Should().Be(published.GetProperty("addresses")[0].GetProperty("encryption").GetRawText(),
                "the revocation carries the published key and binding unchanged");
        }
    }

    [Fact]
    public async Task AP256Participant_ResolvesToItsSigningKey_IsRefusedByDefault_WithTheP256Reason_AndOpensUnderAnOptIn()
    {
        // SEC-016 PR 9, requirements 3 and 7 through the REAL chain: the Tenant publishes a P-256 wallet
        // as v2 with no encryption block (it cannot bind), the Validator admits it, the Register resolver
        // answers its signing key, and the sender's rule (KeyWrapEligibility + IsKeyOfThisWallet) decides.
        var wallet = await NewWalletAsync("NISTP256");
        var payload = await PublishAsync(wallet);
        payload.GetProperty("addresses")[0].TryGetProperty("encryption", out _).Should().BeFalse();
        (await ValidateAsync(payload)).IsValid.Should().BeTrue();

        var resolution = ParticipantKeyResolver.Resolve(Index(payload, wallet.Address)!, wallet.Address, null);

        resolution.Should().NotBeNull("a v2 entry with no encryption block answers its signing key");
        resolution!.PublicKey.Should().Be(wallet.PublicKey);
        Sorcha.Blueprint.Service.Services.Implementation.ActionExecutionService.TryResolveWrapAlgorithm(resolution.Algorithm, out var network)
            .Should().BeTrue();
        Sorcha.Blueprint.Service.Services.Implementation.ActionExecutionService.IsKeyOfThisWallet(wallet.Address, resolution, network)
            .Should().BeTrue("it is the wallet's own key, so the key-to-address check passes");

        KeyWrapEligibility.RefusalFor(wallet.Address, resolution.Algorithm, allowClassicalKeyWrap: false)
            .Should().Be(KeyWrapEligibility.P256HasNoEnvelopeKey(wallet.Address), "the default policy refuses, with the P-256 reason");
        KeyWrapEligibility.RefusalFor(wallet.Address, resolution.Algorithm, allowClassicalKeyWrap: true)
            .Should().BeNull("a register that opts in may wrap classically to the wallet's own key");

        var payloadKey = RandomNumberGenerator.GetBytes(32);
        var wrap = await new CryptoModule().EncryptAsync(payloadKey, (byte)network, Convert.FromBase64String(resolution.PublicKey));
        (await _wallets.DecryptPayloadAsync(wallet.Address, wrap.Value!, resolution.Algorithm, keyVersion: null))
            .Should().Equal(payloadKey, "the legacy ECIES wrap opens through LegacyEnvelopeDecryptor");
    }

    [Fact]
    public async Task AResolutionReadBackWithTheClientsOptions_KeepsEveryBindingField()
    {
        // The Register → Blueprint seam: if these four fields did not bind on the client, every v2
        // recipient would be unresolved and every encrypted submission refused.
        var wallet = await NewWalletAsync("ED25519");
        var payload = await PublishAsync(wallet);
        var resolution = ParticipantKeyResolver.Resolve(Index(payload, wallet.Address)!, wallet.Address, null);

        var serverOptions = new JsonSerializerOptions();
        Sorcha.Serialization.SorchaJson.Configure(serverOptions);
        var read = JsonSerializer.Deserialize<Sorcha.ServiceClients.Register.Models.BatchPublicKeyResponse>(
            JsonSerializer.Serialize(new Sorcha.ServiceClients.Register.Models.BatchPublicKeyResponse
            {
                Resolved = new() { [wallet.Address] = resolution! }
            }, serverOptions),
            Sorcha.Serialization.SorchaJson.Options)!.Resolved[wallet.Address];

        read.KeyVersion.Should().Be(1);
        read.Binding.Should().Be(resolution!.Binding).And.NotBeNullOrEmpty();
        read.SigningPublicKey.Should().Be(wallet.PublicKey);
        read.SigningAlgorithm.Should().Be(wallet.Algorithm);
        EncryptionKeyBinding.Verify(wallet.Address, read.SigningAlgorithm,
                Convert.FromBase64String(read.SigningPublicKey!), read.Algorithm, read.KeyVersion!.Value,
                Convert.FromBase64String(read.PublicKey), Convert.FromBase64String(read.Binding!))
            .Should().Be(EncryptionKeyBindingResult.Valid);
    }

    [Fact]
    public async Task AV1Record_IsStillAdmitted_AndResolvesToTheSigningKey()
    {
        // History: every participant record on a ledger today is v1. It must keep validating.
        var wallet = await NewWalletAsync("ED25519");
        var v1 = Mutate(await PublishAsync(wallet), r =>
        {
            r.Remove("schemaVersion");
            FirstAddress(r).Remove("encryption");
        });

        (await ValidateAsync(v1)).IsValid.Should().BeTrue();
        var resolution = ParticipantKeyResolver.Resolve(Index(v1, wallet.Address)!, wallet.Address, null);
        resolution!.Algorithm.Should().Be("ED25519");
        resolution.PublicKey.Should().Be(wallet.PublicKey);
        resolution.KeyVersion.Should().BeNull();
    }

    // ── F9: a substituted encryption key is refused at every stage ────────────────────────────────

    [Fact]
    public async Task ASubstitutedKemKey_UnderTheVictimsBinding_IsRefusedByTheValidator_AndNeverResolved()
    {
        var victim = await NewWalletAsync("ED25519");
        var attacker = await NewWalletAsync("ED25519");
        var attackerKem = (await _envelopeKeys.GetActiveAsync(attacker.Address))!.PublicKey;

        var forged = Mutate(await PublishAsync(victim), r =>
            FirstAddress(r)["encryption"]!["publicKey"] = Convert.ToBase64String(attackerKem));

        var verdict = await ValidateAsync(forged);
        verdict.IsValid.Should().BeFalse();
        verdict.Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_004");

        // Even if such a record reached an index some other way, the resolver never hands it out.
        (ParticipantKeyResolver.Resolve(Index(forged, victim.Address)!, victim.Address, null))
            .Should().BeNull();
    }

    [Fact]
    public async Task AnAttackersSelfConsistentKeysUnderTheVictimsAddress_AreRefused()
    {
        // The attacker controls every field but the address: their signing key, their KEM key, and a
        // binding their key really signed over the victim's address. Every signature verifies; only
        // the publicKey-to-address check refuses it.
        var victim = await NewWalletAsync("ML-DSA-65");
        var crypto = new CryptoModule();
        var attackerSigning = (await crypto.GenerateKeySetAsync(WalletNetworks.ML_DSA_65)).Value;
        var attackerKem = (await crypto.GenerateKeySetAsync(WalletNetworks.ML_KEM_768)).Value.PublicKey.Key!;
        // A genuine context signature by the attacker's own key, over the VICTIM's address.
        var forgedBinding = EncryptionKeyBinding.Sign(
            victim.Address, "ML-DSA-65", attackerSigning.PrivateKey.Key!, "ML-KEM-768", 1, attackerKem);

        var forged = Mutate(await PublishAsync(victim), r =>
        {
            var address = FirstAddress(r);
            address["publicKey"] = Convert.ToBase64String(attackerSigning.PublicKey.Key!);
            address["encryption"]!["publicKey"] = Convert.ToBase64String(attackerKem);
            address["encryption"]!["binding"] = Convert.ToBase64String(forgedBinding);
        });

        var verdict = await ValidateAsync(forged);
        verdict.IsValid.Should().BeFalse();
        verdict.Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_003");
        (ParticipantKeyResolver.Resolve(Index(forged, victim.Address)!, victim.Address, null))
            .Should().BeNull();
    }

    // ── Review finding B: the v1 downgrade route ───────────────────────────────────────────────────

    [Fact]
    public async Task AV1RecordNamingTheVictimsAddressWithTheAttackersKey_IsRefused_AndNeverResolved_AndNeverWrappedTo()
    {
        // A NEW v1 record: the victim's walletAddress, the attacker's own Ed25519 publicKey, no
        // schemaVersion. Before the fix the validator admitted it (only v2 was key-checked), the index
        // kept it (last writer wins) and the resolver handed the attacker's key to every sender.
        var victim = await NewWalletAsync("ED25519");
        var attacker = await NewWalletAsync("ED25519");
        var v1 = Mutate(await PublishAsync(victim), r =>
        {
            r.Remove("schemaVersion");
            FirstAddress(r).Remove("encryption");
            FirstAddress(r)["publicKey"] = attacker.PublicKey;
        });

        // Consensus: refused, but v1 as such is not (see AV1Record_IsStillAdmitted...).
        (await ValidateAsync(v1)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_003");

        // Non-consensus: even if such a record reached an index, the resolver refuses it...
        var indexed = Index(v1, victim.Address)!;
        ParticipantKeyResolver.Resolve(indexed, victim.Address, null).Should().BeNull();
        ParticipantKeyResolver.Resolve(indexed, victim.Address, "ED25519").Should().BeNull();

        // ...and a sender given it anyway refuses to wrap to it.
        Sorcha.Blueprint.Service.Services.Implementation.ActionExecutionService.IsKeyOfThisWallet(
                victim.Address,
                new Sorcha.ServiceClients.Register.Models.PublicKeyResolution
                {
                    ParticipantId = "p", ParticipantName = "p", Status = "Active",
                    WalletAddress = victim.Address, PublicKey = attacker.PublicKey!, Algorithm = "ED25519"
                },
                WalletNetworks.ED25519)
            .Should().BeFalse();
    }

    [Fact]
    public async Task TheAlgorithmFilter_MatchesTheEncryptionKeyOrTheSigningKey_Deliberately()
    {
        var wallet = await NewWalletAsync("ED25519");
        var record = Index(await PublishAsync(wallet), wallet.Address)!;

        ParticipantKeyResolver.Resolve(record, wallet.Address, null)!.Algorithm.Should().Be("ML-KEM-768", "no filter: the encryption key");
        ParticipantKeyResolver.Resolve(record, wallet.Address, "ML_KEM_768")!.Algorithm.Should().Be("ML-KEM-768");
        var signing = ParticipantKeyResolver.Resolve(record, wallet.Address, "ED25519")!;
        signing.Algorithm.Should().Be("ED25519", "naming the signing algorithm asks for the signing key");
        signing.PublicKey.Should().Be(wallet.PublicKey);
        signing.KeyVersion.Should().BeNull();
        ParticipantKeyResolver.Resolve(record, wallet.Address, "ML-DSA-65").Should().BeNull("matches neither key");
    }

    [Fact]
    public async Task AnUpdateThatWouldDropAPublishedEncryptionKey_IsRefused()
    {
        // Review finding E: the wallet's key cannot be read now (another node, or gone). Publishing the
        // update without it would silently withdraw the wallet's PQC key from every sender.
        var wallet = await NewWalletAsync("ED25519");
        var current = OverTheWire(Index(await PublishAsync(wallet), wallet.Address)!);
        current.Addresses[0].Encryption.Should().NotBeNull("the precondition");
        _tenantRegisterClient.Setup(r => r.GetPublishedParticipantByIdAsync(RegisterId, current.ParticipantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(current);
        _walletClient.Setup(w => w.GetEncryptionKeyAsync(wallet.Address, It.IsAny<CancellationToken>()))
            .ReturnsAsync((WalletEncryptionKeyDto?)null);
        _submitted = null;

        var tenant = new ParticipantPublishingService(
            _tenantRegisterClient.Object, _validatorClient.Object, _walletClient.Object,
            NullLogger<ParticipantPublishingService>.Instance);
        var act = () => tenant.UpdateParticipantAsync(new UpdatePublishedParticipantRequest
        {
            RegisterId = RegisterId, ParticipantId = current.ParticipantId, ParticipantName = "Applicant",
            OrganizationName = "Acme", SignerWalletAddress = wallet.Address,
            Addresses = [new ParticipantAddressRequest { WalletAddress = wallet.Address, PublicKey = wallet.PublicKey!, Algorithm = wallet.Algorithm, Primary = true }]
        });

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*withdraw*");
        _submitted.Should().BeNull("nothing is submitted");
    }

    [Fact]
    public async Task ABindingReplayedFromAnotherWallet_IsRefused()
    {
        var victim = await NewWalletAsync("ED25519");
        var other = await NewWalletAsync("ED25519");
        var otherKey = (await _envelopeKeys.GetActiveAsync(other.Address))!;

        var forged = Mutate(await PublishAsync(victim), r =>
        {
            FirstAddress(r)["encryption"]!["publicKey"] = Convert.ToBase64String(otherKey.PublicKey);
            FirstAddress(r)["encryption"]!["binding"] = Convert.ToBase64String(otherKey.BindingSignature);
        });

        (await ValidateAsync(forged)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_004");
    }

    [Fact]
    public async Task AChangedKeyVersion_IsRefused()
    {
        var victim = await NewWalletAsync("ED25519");
        var forged = Mutate(await PublishAsync(victim), r => FirstAddress(r)["encryption"]!["keyVersion"] = 2);

        (await ValidateAsync(forged)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_004");
    }

    [Fact]
    public async Task AV2RecordWhoseSigningKeyIsNotTheAddresses_IsRefused_EvenWithoutAnEncryptionBlock()
    {
        var victim = await NewWalletAsync("ED25519");
        var other = await NewWalletAsync("ED25519");
        var forged = Mutate(await PublishAsync(victim), r =>
        {
            FirstAddress(r).Remove("encryption");
            FirstAddress(r)["publicKey"] = other.PublicKey;
        });

        (await ValidateAsync(forged)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_003");
    }

    [Theory]
    [InlineData(1)]
    [InlineData(3)]
    public async Task AnUnknownSchemaVersion_IsRefused(int version)
    {
        var wallet = await NewWalletAsync("ED25519");
        var forged = Mutate(await PublishAsync(wallet), r => r["schemaVersion"] = version);

        (await ValidateAsync(forged)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_001");
    }

    [Fact]
    public async Task AnEncryptionBlockInAV1Record_IsRefusedBySchema_NotSilentlyIgnored()
    {
        // A v1 record cannot carry an encryption block (v1 is additionalProperties:false), so stripping
        // the version marker is not a way around binding verification.
        var wallet = await NewWalletAsync("ED25519");
        var downgraded = Mutate(await PublishAsync(wallet), r => r.Remove("schemaVersion"));

        (await ValidateAsync(downgraded)).Errors.Should().Contain(e => e.Code == "VAL_PARTICIPANT_001");
    }
}
