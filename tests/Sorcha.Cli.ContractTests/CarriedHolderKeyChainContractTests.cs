// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Blueprint.Models;
using Sorcha.Blueprint.Service.Services.Implementation;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;
using Sorcha.Cryptography.Utilities;
using Sorcha.TransactionHandler.Encryption;
using Sorcha.TransactionHandler.Encryption.Models;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Endpoints;
using Sorcha.Wallet.Service.Services.Implementation;

namespace Sorcha.Cli.ContractTests;

/// <summary>
/// SEC-016 PR 9, Feature 137: a citizen's carried delivery key, across every service that touches it,
/// each running PRODUCTION code. The Wallet's <see cref="HolderKeyService"/> answers
/// <c>GET /api/v1/wallet/holder-keys</c> (serialised with the Wallet's JSON options); a renderer copies
/// each wire field into the same-named leaf; the Blueprint Service reads the leaves back
/// (<c>ResolveCarriedHolderKeys</c>), verifies the key is the wallet's own (<c>ToCarriedRecipient</c>)
/// and wraps to it (<see cref="EncryptionPipelineService"/>); the Wallet opens the wrap.
/// </summary>
public class CarriedHolderKeyChainContractTests
{
    private readonly InMemoryWalletRepository _repository = new();
    private readonly WalletManager _wallets;
    private readonly HolderKeyService _holderKeys;

    public CarriedHolderKeyChainContractTests()
    {
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(NullLogger<LocalEncryptionProvider>.Instance),
            crypto, new WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        var purposeKeys = new PurposeKeyCustodian(kms, _repository, new WalletServicePurposeKeyPlan());
        var envelopeKeys = new EnvelopeKeyCustodian(kms, _repository);
        _wallets = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance),
            new DelegationService(_repository, NullLogger<DelegationService>.Instance),
            _repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: purposeKeys,
            envelopeKeyCustodian: envelopeKeys);
        IDistributedCache cache = new MemoryDistributedCache(Options.Create(new MemoryDistributedCacheOptions()));
        _holderKeys = new HolderKeyService(_repository, purposeKeys, envelopeKeys, cache, NullLogger<HolderKeyService>.Instance);
    }

    [Fact]
    public async Task TheHolderKeysAnswer_CarriesABoundKemKey_ThatTheIssuerWrapsTo_AndTheWalletOpens()
    {
        // ED25519 only: an ML-DSA / P-256 wallet's slot-108 holder JWK hits the pre-existing #1815.
        var (citizen, _) = await _wallets.CreateWalletAsync("citizen", "ED25519", "owner", "tenant", wordCount: 12);
        var leaves = await CarriedLeavesAsync(citizen.Address);

        leaves["algorithm"].GetString().Should().Be("ML-KEM-768", "the delivery key is the envelope key, never the signing key");

        var carried = ActionExecutionService.ResolveCarriedHolderKeys(Merged(leaves), "/holderKeys/holderJwk");
        var recipient = ActionExecutionService.ToCarriedRecipient(citizen.Address, carried);

        recipient.Should().NotBeNull("the binding the Wallet signed verifies at the Blueprint Service");
        recipient!.Algorithm.Should().Be(WalletNetworks.ML_KEM_768);
        recipient.KeyVersion.Should().Be(1);

        // Wrap through the real pipeline and open through the real Wallet, by the recorded fields.
        var sealedGroups = await new EncryptionPipelineService(new SymmetricCrypto(), new CryptoModule(),
                NullLogger<EncryptionPipelineService>.Instance)
            .EncryptDisclosedPayloadsAsync(
            [
                new DisclosureGroup
                {
                    GroupId = new string('a', 64),
                    DisclosedFields = ["/credential"],
                    FilteredPayload = new Dictionary<string, object> { ["/credential"] = "sealed" },
                    Recipients = [recipient]
                }
            ]);
        sealedGroups.Success.Should().BeTrue(sealedGroups.Error);
        var group = sealedGroups.Groups.Single();
        var wrap = group.WrappedKeys.Single();
        wrap.WrapVersion.Should().Be(2);
        wrap.KeyVersion.Should().Be(1);

        var payloadKey = await _wallets.DecryptPayloadAsync(citizen.Address, wrap.EncryptedKey,
            wrap.Algorithm.ToString(), wrap.KeyVersion, wrap.WrapVersion, group.GroupId, wrap.WalletAddress);
        using var cipher = new SymmetricCiphertext
        {
            Data = group.Ciphertext, Key = payloadKey, IV = group.Nonce, Type = EncryptionType.XCHACHA20_POLY1305
        };
        (await new SymmetricCrypto().DecryptAsync(cipher)).IsSuccess.Should().BeTrue();
    }

    [Fact]
    public async Task ASubstitutedKemKey_UnderTheCitizensBinding_IsNotTheCitizensOwn()
    {
        // F9 on the carried path: the wire answer is real, then one leaf is swapped for another wallet's
        // KEM key. The binding covers the key, so the issuer refuses it.
        var (citizen, _) = await _wallets.CreateWalletAsync("citizen", "ED25519", "owner", "tenant", wordCount: 12);
        var (attacker, _) = await _wallets.CreateWalletAsync("attacker", "ED25519", "owner-2", "tenant", wordCount: 12);
        var leaves = await CarriedLeavesAsync(citizen.Address);
        var attackerLeaves = await CarriedLeavesAsync(attacker.Address);
        leaves["encryptionPublicKey"] = attackerLeaves["encryptionPublicKey"];

        var carried = ActionExecutionService.ResolveCarriedHolderKeys(Merged(leaves), "/holderKeys/holderJwk");

        ActionExecutionService.ToCarriedRecipient(citizen.Address, carried).Should().BeNull();
        ActionExecutionService.ToCarriedRecipient(attacker.Address, carried).Should().BeNull(
            "the citizen's binding names the citizen's address, not the attacker's");
    }

    /// <summary>
    /// The wire answer, read as the renderer reads it: every field it writes is copied into the leaf of
    /// the same name. Pins that the wire names ARE the leaf names the issuer reads.
    /// </summary>
    private async Task<Dictionary<string, JsonElement>> CarriedLeavesAsync(string walletAddress)
    {
        var response = HolderKeysResponse.From(await _holderKeys.GetDeliveryKeysAsync(walletAddress));
        var options = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        Sorcha.Serialization.SorchaJson.Configure(options);
        var wire = JsonSerializer.SerializeToElement(response, options);

        var leaves = new Dictionary<string, JsonElement>();
        foreach (var leaf in HolderKeySchemaExtension.CarriedLeafNames.Concat(HolderKeySchemaExtension.CarriedBindingLeafNames))
        {
            wire.TryGetProperty(leaf, out var value).Should().BeTrue($"the holder-keys answer must carry '{leaf}' for a bound key");
            leaves[leaf] = value.Clone();
        }

        return leaves;
    }

    private static Dictionary<string, object> Merged(Dictionary<string, JsonElement> leaves) =>
        new() { ["holderKeys"] = JsonSerializer.SerializeToElement(leaves) };
}
