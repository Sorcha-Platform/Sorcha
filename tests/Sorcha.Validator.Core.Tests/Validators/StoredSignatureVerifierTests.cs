// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Validator.Core.Validators;
using Xunit;

namespace Sorcha.Validator.Core.Tests.Validators;

/// <summary>
/// SEC-016 PR 10d: re-verifying a stored transaction and docket from their own data, with the real
/// <see cref="CryptoModule"/>. Both shapes: <c>Signatures[]</c> (PR 10 onward) and the legacy
/// <c>Signature</c> alone, where a <c>ws1</c> sender supplies the key and (by its network byte, never
/// the signature length) the algorithm.
/// </summary>
public class StoredSignatureVerifierTests
{
    private static readonly CryptoModule Crypto = new();
    private static readonly WalletUtilities Addresses = new();
    private readonly StoredSignatureVerifier _verifier = new(Crypto);

    public static TheoryData<WalletNetworks> SigningAlgorithms() => new()
    {
        WalletNetworks.ED25519, WalletNetworks.NISTP256, WalletNetworks.ML_DSA_65,
        WalletNetworks.SLH_DSA_128s, WalletNetworks.SLH_DSA_192s,
    };

    // --- Signatures[] present ---

    [Theory]
    [MemberData(nameof(SigningAlgorithms))]
    public async Task WithSignatures_SenderIsTheKeysAddress_Verified(WalletNetworks network)
    {
        var (tx, key) = await SignedAsync(network);

        var result = await _verifier.VerifyTransactionAsync(tx);

        result.Verdict.Should().Be(StoredSignatureVerdict.Verified, result.Reason);
        result.Algorithm.Should().Be(AlgorithmMapper.ToAlgorithmName(network));
        result.PublicKey.Should().Equal(key.Public);
    }

    [Fact]
    public async Task WithSignatures_TheLegacySignatureDisagrees_IsRefused()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ML_DSA_65);
        tx.Signature = Base64Url.EncodeToString(RandomNumberGenerator.GetBytes(64));

        var result = await _verifier.VerifyTransactionAsync(tx);

        result.IsRefusal.Should().BeTrue();
        result.Code.Should().Be(StoredSignatureVerifier.DisagreementCode);
        StoredSignatureVerifier.CheckAgreement(tx)!.Code.Should().Be(StoredSignatureVerifier.DisagreementCode);
    }

    [Fact]
    public async Task WithSignatures_StandardBase64LegacySignatureOfTheSameBytes_Agrees()
    {
        // The genesis ceremony emits standard base64; the projection and Mongo emit base64url. The rule
        // compares decoded bytes, not strings.
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signature = Convert.ToBase64String(Base64Url.DecodeFromChars(tx.Signature));

        (await _verifier.VerifyTransactionAsync(tx)).Verdict.Should().Be(StoredSignatureVerdict.Verified);
    }

    [Fact]
    public async Task WithSignatures_EmptyArray_IsRefused()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures = [];

        (await _verifier.VerifyTransactionAsync(tx)).Code.Should().Be(StoredSignatureVerifier.DisagreementCode);
    }

    [Fact]
    public async Task WithSignatures_Tampered_IsRefused()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ML_DSA_65);
        var bytes = Base64Url.DecodeFromChars(tx.Signature);
        bytes[0] ^= 0xFF;
        tx.Signature = tx.Signatures![0].Signature = Base64Url.EncodeToString(bytes);

        (await _verifier.VerifyTransactionAsync(tx)).Code.Should().Be(StoredSignatureVerifier.InvalidSignatureCode);
    }

    [Theory]
    [InlineData("NOT-AN-ALGORITHM")]
    [InlineData("ML-KEM-768")]
    public async Task WithSignatures_NotASigningAlgorithm_IsRefused(string label)
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures![0].Algorithm = label;

        (await _verifier.VerifyTransactionAsync(tx)).Code.Should().Be(StoredSignatureVerifier.UnsupportedAlgorithmCode);
    }

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task WithSignatures_SenderIsAnotherWalletsAddress_IsRefused(WalletNetworks network)
    {
        var (tx, _) = await SignedAsync(network);
        var other = await KeysAsync(network);
        tx.SenderWallet = Addresses.PublicKeyToWallet(other.Public, (byte)network)!;

        (await _verifier.VerifyTransactionAsync(tx)).Code.Should().Be(StoredSignatureVerifier.SenderNotAnchoredCode);
    }

    [Fact]
    public async Task WithSignatures_SenderIsTheDerivedKeyItself_Verified()
    {
        // The purpose-key producers claim no address; the projection then stores base64url(key).
        var (tx, key) = await SignedAsync(WalletNetworks.ED25519);
        tx.SenderWallet = Base64Url.EncodeToString(key.Public);

        (await _verifier.VerifyTransactionAsync(tx)).Verdict.Should().Be(StoredSignatureVerdict.Verified);
    }

    [Theory]
    [InlineData("genesis-ceremony")]
    [InlineData("system")]
    public async Task WithSignatures_SenderIsALabel_VerifiedButNotAddressAnchored(string sender)
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.SenderWallet = sender;

        (await _verifier.VerifyTransactionAsync(tx)).Verdict.Should().Be(StoredSignatureVerdict.VerifiedNotAddressAnchored);
    }

    // --- Legacy: no Signatures[] ---

    [Fact]
    public async Task Legacy_Ws1Ed25519_VerifiesFromTheAddressAlone()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures = null;

        var result = await _verifier.VerifyTransactionAsync(tx);

        result.Verdict.Should().Be(StoredSignatureVerdict.Verified, result.Reason);
        result.Algorithm.Should().Be("ED25519", "the algorithm comes from the address's network byte");
    }

    [Fact]
    public async Task Legacy_Ws1Ed25519_Tampered_IsRefused()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures = null;
        var bytes = Base64Url.DecodeFromChars(tx.Signature);
        bytes[^1] ^= 0x01;
        tx.Signature = Base64Url.EncodeToString(bytes);

        (await _verifier.VerifyTransactionAsync(tx)).Code.Should().Be(StoredSignatureVerifier.InvalidSignatureCode);
    }

    [Fact]
    public async Task Legacy_Ws2_IsUnverifiable_NeverAPass()
    {
        // research F1: a ws2 address is SHA-256(network || key); the key cannot be recovered from it.
        var (tx, _) = await SignedAsync(WalletNetworks.ML_DSA_65);
        tx.Signatures = null;

        var result = await _verifier.VerifyTransactionAsync(tx);

        result.Verdict.Should().Be(StoredSignatureVerdict.Unverifiable);
        result.Reason.Should().Contain("ws2");
    }

    [Fact]
    public async Task Legacy_P256Ws1_IsUnverifiable_BecauseTheAddressDoesNotDecode()
    {
        var (tx, _) = await SignedAsync(WalletNetworks.NISTP256);
        tx.Signatures = null;

        var result = await _verifier.VerifyTransactionAsync(tx);

        result.Verdict.Should().Be(StoredSignatureVerdict.Unverifiable);
        result.Reason.Should().Contain("90-character");
    }

    [Theory]
    [InlineData("system")]
    [InlineData("genesis-ceremony")]
    public async Task Legacy_NonAddressSender_IsUnverifiable(string sender)
    {
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures = null;
        tx.SenderWallet = sender;

        (await _verifier.VerifyTransactionAsync(tx)).Verdict.Should().Be(StoredSignatureVerdict.Unverifiable);
    }

    [Fact]
    public async Task Legacy_RevocationWrittenByTheRegister_DoesNotVerify()
    {
        // VerificationEndpoints writes a revocation with Signature = the signer's ADDRESS (a string,
        // "for authority traceability"), not a signature. Re-verification must say so, not pass it.
        var (tx, _) = await SignedAsync(WalletNetworks.ED25519);
        tx.Signatures = null;
        tx.Signature = tx.SenderWallet;

        (await _verifier.VerifyTransactionAsync(tx)).IsRefusal.Should().BeTrue();
    }

    // --- Docket proposer ---

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task Proposer_SignatureOverTheDocketHash_Verified(WalletNetworks network)
    {
        var docket = await SignedDocketAsync(network);

        (await _verifier.VerifyProposerAsync(docket)).Verdict.Should().Be(StoredSignatureVerdict.Verified);
    }

    [Fact]
    public async Task Proposer_OverADifferentHash_IsRefused()
    {
        var docket = await SignedDocketAsync(WalletNetworks.ED25519);
        docket.Hash = new string('0', 64);

        (await _verifier.VerifyProposerAsync(docket)).Code.Should().Be(StoredSignatureVerifier.InvalidSignatureCode);
    }

    [Fact]
    public async Task Proposer_Absent_IsUnverifiable()
    {
        var docket = await SignedDocketAsync(WalletNetworks.ED25519);
        docket.ProposerSignature = null;

        (await _verifier.VerifyProposerAsync(docket)).Verdict.Should().Be(StoredSignatureVerdict.Unverifiable);
    }

    // --- Fixtures: signed exactly as the Validator verifies on submission ---

    internal sealed record Keys(byte[] Public, byte[] Private);

    internal static async Task<Keys> KeysAsync(WalletNetworks network)
    {
        var set = (await Crypto.GenerateKeySetAsync(network)).Value!;
        return new Keys(set.PublicKey.Key!, set.PrivateKey.Key!);
    }

    internal static async Task<(TransactionModel Tx, Keys Key)> SignedAsync(WalletNetworks network)
    {
        var key = await KeysAsync(network);
        var txId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var payloadHash = Convert.ToHexString(SHA256.HashData("{\"a\":1}"u8.ToArray())).ToLowerInvariant();
        var digest = SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));
        var signature = Base64Url.EncodeToString((await Crypto.SignAsync(digest, (byte)network, key.Private)).Value!);

        return (new TransactionModel
        {
            TxId = txId,
            RegisterId = "r",
            SenderWallet = Addresses.PublicKeyToWallet(key.Public, (byte)network)!,
            Payloads = [new PayloadModel { Hash = payloadHash, Data = "eyJhIjoxfQ", ContentEncoding = "base64url" }],
            Signature = signature,
            Signatures =
            [
                new LedgerSignature
                {
                    Algorithm = AlgorithmMapper.ToAlgorithmName(network),
                    PublicKey = Base64Url.EncodeToString(key.Public),
                    Signature = signature,
                }
            ],
        }, key);
    }

    private static async Task<DocketHeader> SignedDocketAsync(WalletNetworks network)
    {
        var key = await KeysAsync(network);
        var hash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var signature = (await Crypto.SignAsync(Convert.FromHexString(hash), (byte)network, key.Private)).Value!;
        return new DocketHeader
        {
            Id = 1,
            RegisterId = "r",
            Hash = hash,
            ProposerSignature = new LedgerSignature
            {
                Algorithm = AlgorithmMapper.ToAlgorithmName(network),
                PublicKey = Base64Url.EncodeToString(key.Public),
                Signature = Base64Url.EncodeToString(signature),
            },
        };
    }
}
