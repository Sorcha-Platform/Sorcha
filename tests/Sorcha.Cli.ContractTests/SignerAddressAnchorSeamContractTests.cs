// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using ValidatorTransaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Cli.ContractTests;

/// <summary>
/// SEC-016 PR 10b, the seam under <c>VAL_SIG_004</c>: the Validator now requires a signature whose
/// <c>SignedBy</c> names a wallet address to have been made with that wallet's key. The producers that
/// set <c>SignedBy</c> (Blueprint action submission, Tenant participant publishing) sign with the
/// wallet's PRIMARY key and pass the wallet's own address. This drives the real
/// <see cref="WalletManager"/> sign path and the real <see cref="ValidationEngine"/> for every
/// phrase-backed algorithm, so the rule is proved against what the wallet actually returns — the key
/// bytes and the address encoding — not against a test's idea of them.
/// </summary>
public class SignerAddressAnchorSeamContractTests
{
    private sealed class NoRecoveryKeys : IRecoveryKeyService
    {
        public Task<byte[]> GenerateRecoveryKeyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> WrapRecoveryKeyAsync(byte[] recoveryKey, byte[] recipientPublicKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> UnwrapRecoveryKeyAsync(string encryptedRecoveryKey, byte[] recipientPrivateKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> EncryptMasterKeyAsync(byte[] masterKey, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DecryptMasterKeyAsync(string encryptedBlob, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    private readonly WalletManager _wallets;
    private readonly ValidationEngine _validator;

    public SignerAddressAnchorSeamContractTests()
    {
        var repository = new InMemoryWalletRepository();
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(NullLogger<LocalEncryptionProvider>.Instance),
            crypto, new WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        _wallets = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance),
            new DelegationService(repository, NullLogger<DelegationService>.Instance),
            repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            new NoRecoveryKeys(),
            purposeKeyCustodian: new PurposeKeyCustodian(kms, repository, new WalletServicePurposeKeyPlan()));

        _validator = new ValidationEngine(
            Options.Create(new ValidationEngineConfiguration { EnableSignatureVerification = true }),
            Mock.Of<IBlueprintCache>(),
            new HashProvider(),
            crypto,
            new WalletUtilities(),
            Mock.Of<IRegisterServiceClient>(),
            Mock.Of<IRightsEnforcementService>(),
            NullLogger<ValidationEngine>.Instance);
    }

    public static TheoryData<string> PhraseBackedAlgorithms() => new()
    {
        "ED25519", "NISTP256", "ML-DSA-65", "SLH-DSA-128s", "SLH-DSA-192s",
    };

    [Theory]
    [MemberData(nameof(PhraseBackedAlgorithms))]
    public async Task PrimaryKeySignature_ClaimingItsOwnWalletAddress_PassesTheAnchor(string algorithm)
    {
        var wallet = (await _wallets.CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12)).Wallet;

        // Exactly what Blueprint (BuiltTransaction.SigningData) and Tenant (ParticipantPublishingService)
        // sign: UTF-8 "{TxId}:{PayloadHash}", not pre-hashed, primary key, SignedBy = the wallet address.
        var (txId, payloadHash, payload) = Fixture();
        var signed = await _wallets.SignTransactionWithAlgorithmAsync(
            wallet.Address, Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"), derivationPath: null, isPreHashed: false);

        var result = await _validator.VerifySignaturesAsync(Tx(txId, payloadHash, payload, signed.PublicKey,
            signed.Signature, signed.Algorithm, signedBy: wallet.Address));

        result.Errors.Should().BeEmpty($"{algorithm}: the wallet's own primary-key signature must anchor to its address");
    }

    [Theory]
    [MemberData(nameof(PhraseBackedAlgorithms))]
    public async Task PurposeKeySignature_ClaimingTheWalletAddress_IsRefused(string algorithm)
    {
        // Pins why the purpose-key producers must NOT set SignedBy: a derived key is not the address's
        // key. (They set none today, so their SenderWallet becomes base64url(derived key).)
        var wallet = (await _wallets.CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12)).Wallet;
        var (txId, payloadHash, payload) = Fixture();
        var digest = System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));
        var signed = await _wallets.SignTransactionWithAlgorithmAsync(
            wallet.Address, digest, SorchaDerivationPaths.RegisterControl, isPreHashed: true);

        var asClaim = await _validator.VerifySignaturesAsync(Tx(txId, payloadHash, payload, signed.PublicKey,
            signed.Signature, signed.Algorithm, signedBy: wallet.Address));
        var unclaimed = await _validator.VerifySignaturesAsync(Tx(txId, payloadHash, payload, signed.PublicKey,
            signed.Signature, signed.Algorithm, signedBy: null));

        asClaim.Errors.Should().Contain(e => e.Code == "VAL_SIG_004");
        unclaimed.Errors.Should().BeEmpty("the same signature with no address claim still verifies");
    }

    private static (string TxId, string PayloadHash, JsonElement Payload) Fixture()
    {
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"note":"sec-016 pr 10b seam"}""");
        var payloadHash = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
            Encoding.UTF8.GetBytes(payload.GetRawText()))).ToLowerInvariant();
        return (Convert.ToHexString(Guid.NewGuid().ToByteArray()).ToLowerInvariant().PadRight(64, '0'), payloadHash, payload);
    }

    private static ValidatorTransaction Tx(string txId, string payloadHash, JsonElement payload, byte[] publicKey,
        byte[] signature, string algorithm, string? signedBy) => new()
    {
        TransactionId = txId,
        RegisterId = "register-anchor",
        Payload = payload,
        PayloadHash = payloadHash,
        CreatedAt = DateTimeOffset.UtcNow,
        Signatures =
        [
            new RegisterSignature
            {
                PublicKey = publicKey,
                SignatureValue = signature,
                Algorithm = algorithm,
                SignedAt = DateTimeOffset.UtcNow,
                SignedBy = signedBy,
            }
        ],
    };
}
