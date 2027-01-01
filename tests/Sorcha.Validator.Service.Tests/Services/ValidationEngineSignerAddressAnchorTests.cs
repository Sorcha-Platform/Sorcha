// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 10b, <c>VAL_SIG_004</c>: a signature whose <c>SignedBy</c> names a Sorcha wallet address
/// must have been made with that wallet's key (ws1: the key is encoded in the address; ws2: the address
/// is a hash of it). Real <see cref="ValidationEngine"/>, real <see cref="CryptoModule"/>.
/// </summary>
/// <remarks>
/// Before this rule a valid signature by key K could carry any <c>SignedBy</c>. The engine trusts that
/// value downstream — it is the sequence-replay key, the revocation-authority identity, and the
/// persisted <c>SenderWallet</c> — so an attacker could sign with their own key while claiming the
/// victim's address.
/// </remarks>
public class ValidationEngineSignerAddressAnchorTests
{
    private readonly CryptoModule _crypto = new();
    private static readonly WalletUtilities Addresses = new();

    public static TheoryData<WalletNetworks> SigningAlgorithms() => new()
    {
        WalletNetworks.ED25519,
        WalletNetworks.NISTP256,
        WalletNetworks.ML_DSA_65,
        WalletNetworks.SLH_DSA_128s,
    };

    [Theory]
    [MemberData(nameof(SigningAlgorithms))]
    public async Task SignedByIsTheSignersOwnAddress_Verifies(WalletNetworks network)
    {
        var signer = await KeysAsync(network);
        var own = Addresses.PublicKeyToWallet(signer.Public, (byte)network);
        own.Should().NotBeNull("the precondition: the key has an address");
        var tx = await SignedAsync(signer, network, signedBy: own);

        var result = await Engine().VerifySignaturesAsync(tx);

        result.Errors.Should().BeEmpty();
    }

    [Theory]
    [MemberData(nameof(SigningAlgorithms))]
    public async Task SignedByIsAnotherWalletsAddress_IsRefused(WalletNetworks network)
    {
        var attacker = await KeysAsync(network);
        var victim = await KeysAsync(network);
        var victimAddress = Addresses.PublicKeyToWallet(victim.Public, (byte)network);
        victimAddress.Should().NotBeNull("the precondition: the victim has an address");
        // A genuine signature by the attacker's key, claiming the victim's address.
        var tx = await SignedAsync(attacker, network, signedBy: victimAddress);

        var result = await Engine().VerifySignaturesAsync(tx);

        result.IsValid.Should().BeFalse();
        result.Errors.Should().ContainSingle(e => e.Code == "VAL_SIG_004")
            .Which.Message.Should().Contain(victimAddress);
    }

    [Fact]
    public async Task P256AddressClaim_IsAnchored_EvenThoughTheAddressIsTooLongToDecode()
    {
        // A P-256 ws1 address is 114 characters, over Bech32's 90-character limit, so
        // WalletUtilities.WalletToPublicKey returns null for it. A decode-based "is this an address?"
        // test would exempt every P-256 claim from the anchor; the rule recognises the prefix instead.
        var attacker = await KeysAsync(WalletNetworks.NISTP256);
        var victim = await KeysAsync(WalletNetworks.NISTP256);
        var victimAddress = Addresses.PublicKeyToWallet(victim.Public, (byte)WalletNetworks.NISTP256)!;
        Addresses.WalletToPublicKey(victimAddress).Should().BeNull("the precondition this test is about");

        var tx = await SignedAsync(attacker, WalletNetworks.NISTP256, signedBy: victimAddress);

        (await Engine().VerifySignaturesAsync(tx)).Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
    }

    [Fact]
    public async Task MalformedAddressClaim_IsRefused()
    {
        var signer = await KeysAsync(WalletNetworks.ED25519);
        var tx = await SignedAsync(signer, WalletNetworks.ED25519, signedBy: "ws11notarealaddress");

        (await Engine().VerifySignaturesAsync(tx)).Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
    }

    [Fact]
    public async Task SignedByIsAPostQuantumAddressOfTheSameKey_UnderAClassicalLabel_IsRefused()
    {
        // The label and the address must agree too: the same address is the key under ONE algorithm.
        var signer = await KeysAsync(WalletNetworks.ED25519);
        var pqcShapedAddress = Addresses.PublicKeyToWallet(signer.Public, (byte)WalletNetworks.ML_DSA_65)!;
        var tx = await SignedAsync(signer, WalletNetworks.ED25519, signedBy: pqcShapedAddress);

        var result = await Engine().VerifySignaturesAsync(tx);

        result.Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("genesis-ceremony")]
    [InlineData("validator-1")]
    public async Task SignedByIsNotAnAddress_IsNotAnAddressClaim_AndStillVerifies(string? signedBy)
    {
        // The purpose-key producers (register control, blueprint publish, governance, crypto policy)
        // set no SignedBy; genesis ingestion sets "genesis-ceremony". None is an address claim, so none
        // is anchored — and none is exempted from the signature check either.
        var signer = await KeysAsync(WalletNetworks.ED25519);
        var tx = await SignedAsync(signer, WalletNetworks.ED25519, signedBy);

        var result = await Engine().VerifySignaturesAsync(tx);

        result.Errors.Should().BeEmpty();
    }

    [Fact]
    public async Task SignedByIsNotAnAddress_ButTheSignatureIsBad_IsStillRefused()
    {
        var signer = await KeysAsync(WalletNetworks.ED25519);
        var tx = await SignedAsync(signer, WalletNetworks.ED25519, "genesis-ceremony");
        tx.Signatures[0].SignatureValue[0] ^= 0xFF;

        var result = await Engine().VerifySignaturesAsync(tx);

        result.Errors.Should().Contain(e => e.Code == "VAL_SIG_002");
    }

    [Theory]
    [InlineData(" ")]
    [InlineData("\u200B")]
    [InlineData("\t")]
    public async Task AddressClaimWithALeadingInvisibleCharacter_IsRefused(string prefix)
    {
        // Classification is by prefix; " ws11…" or a zero-width space would otherwise escape the anchor.
        var attacker = await KeysAsync(WalletNetworks.ED25519);
        var victim = await KeysAsync(WalletNetworks.ED25519);
        var disguised = prefix + Addresses.PublicKeyToWallet(victim.Public, (byte)WalletNetworks.ED25519);
        var tx = await SignedAsync(attacker, WalletNetworks.ED25519, signedBy: disguised);

        (await Engine().VerifySignaturesAsync(tx)).Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
    }

    [Fact]
    public async Task AddressClaimWithTrailingWhitespace_IsRefused()
    {
        var signer = await KeysAsync(WalletNetworks.ED25519);
        var own = Addresses.PublicKeyToWallet(signer.Public, (byte)WalletNetworks.ED25519) + " ";
        var tx = await SignedAsync(signer, WalletNetworks.ED25519, signedBy: own);

        (await Engine().VerifySignaturesAsync(tx)).Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
    }

    [Fact]
    public async Task ForgedAddressClaim_DoesNotBurnTheVictimsSequenceNumber()
    {
        // Review finding (confirmed by probe): replay protection ran after a failed signature step and
        // consumed the NAMED wallet's next sequence number, so a forged claim was a VAL_REPLAY_002 DoS on
        // the victim. Through the real engine, with the sequence store's contract.
        var sequences = new CountingSequenceStore();
        var attacker = await KeysAsync(WalletNetworks.ED25519);
        var victim = await KeysAsync(WalletNetworks.ED25519);
        var victimAddress = Addresses.PublicKeyToWallet(victim.Public, (byte)WalletNetworks.ED25519)!;

        var forged = await SignedAsync(attacker, WalletNetworks.ED25519, signedBy: victimAddress, sequence: 1);
        var forgedResult = await FullEngine(sequences).ValidateTransactionAsync(forged);

        forgedResult.Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
        sequences.Last("test-register", victimAddress).Should().Be(0, "an unproven SignedBy must not consume a sequence number");

        var genuine = await SignedAsync(victim, WalletNetworks.ED25519, signedBy: victimAddress, sequence: 1);
        var genuineResult = await FullEngine(sequences).ValidateTransactionAsync(genuine);

        genuineResult.Errors.Should().NotContain(e => e.Code.StartsWith("VAL_REPLAY"));
        sequences.Last("test-register", victimAddress).Should().Be(1);
    }

    /// <summary>The <see cref="IWalletSequenceRepository"/> contract: atomic compare-and-increment.</summary>
    private sealed class CountingSequenceStore : IWalletSequenceRepository
    {
        private readonly Dictionary<(string, string), ulong> _last = new();

        public ulong Last(string registerId, string wallet) => _last.GetValueOrDefault((registerId, wallet));

        public Task<ulong> GetSequenceNumberAsync(string registerId, string walletAddress, CancellationToken ct = default) =>
            Task.FromResult(Last(registerId, walletAddress));

        public Task<bool> ValidateAndIncrementAsync(string registerId, string walletAddress, ulong expectedSequence, string transactionId, CancellationToken ct = default)
        {
            if (expectedSequence == 0 || Last(registerId, walletAddress) != expectedSequence - 1)
                return Task.FromResult(false);
            _last[(registerId, walletAddress)] = expectedSequence;
            return Task.FromResult(true);
        }
    }

    private ValidationEngine FullEngine(IWalletSequenceRepository sequences) => new(
        Options.Create(new ValidationEngineConfiguration
        {
            EnableSchemaValidation = false,
            EnableSignatureVerification = true,
            EnableChainValidation = false,
            EnableBlueprintConformance = false,
            EnableGovernanceValidation = false,
            EnableFileReferenceValidation = false,
            EnableRoutingValidation = false,
            EnableCryptoPolicyValidation = false,
            EnableParallelValidation = false,
            MaxClockSkew = TimeSpan.FromMinutes(5),
            MaxTransactionAge = TimeSpan.FromHours(1),
        }),
        new Mock<IBlueprintCache>().Object,
        new HashProvider(),
        _crypto,
        new WalletUtilities(),
        new Mock<IRegisterServiceClient>().Object,
        new Mock<IRightsEnforcementService>().Object,
        new Mock<ILogger<ValidationEngine>>().Object,
        walletSequenceRepository: sequences);

    private sealed record Keys(byte[] Public, byte[] Private);

    private async Task<Keys> KeysAsync(WalletNetworks network)
    {
        var set = await _crypto.GenerateKeySetAsync(network);
        set.IsSuccess.Should().BeTrue(set.ErrorMessage);
        return new Keys(set.Value!.PublicKey.Key!, set.Value.PrivateKey.Key!);
    }

    private async Task<Transaction> SignedAsync(Keys keys, WalletNetworks network, string? signedBy, ulong sequence = 0)
    {
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"note":"sec-016 pr 10b"}""");
        var payloadHash = Convert.ToHexString(
            SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()))).ToLowerInvariant();
        var txId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var signedHash = SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));
        var signature = await _crypto.SignAsync(signedHash, (byte)network, keys.Private);
        signature.IsSuccess.Should().BeTrue(signature.ErrorMessage);

        return new Transaction
        {
            TransactionId = txId,
            RegisterId = "test-register",
            BlueprintId = "bp-1",
            ActionId = "1",
            SequenceNumber = sequence,
            Payload = payload,
            PayloadHash = payloadHash,
            CreatedAt = DateTimeOffset.UtcNow,
            Signatures =
            [
                new RegisterSignature
                {
                    PublicKey = keys.Public,
                    SignatureValue = signature.Value!,
                    Algorithm = AlgorithmMapper.ToAlgorithmName(network),
                    SignedAt = DateTimeOffset.UtcNow,
                    SignedBy = signedBy,
                }
            ],
        };
    }

    private ValidationEngine Engine() => new(
        Options.Create(new ValidationEngineConfiguration { EnableSignatureVerification = true }),
        new Mock<IBlueprintCache>().Object,
        new HashProvider(),
        _crypto,
        // A mock that recognises NO address: the anchor must not depend on the injected utilities,
        // or substituting them would switch it off.
        new Mock<Sorcha.Cryptography.Interfaces.IWalletUtilities>().Object,
        new Mock<IRegisterServiceClient>().Object,
        new Mock<IRightsEnforcementService>().Object,
        new Mock<ILogger<ValidationEngine>>().Object);
}
