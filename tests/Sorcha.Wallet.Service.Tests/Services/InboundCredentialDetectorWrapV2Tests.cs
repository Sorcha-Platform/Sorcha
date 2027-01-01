// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using System.Text.Json;

using FluentAssertions;

using Microsoft.Extensions.Logging.Abstractions;

using Moq;

using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Register.Models;
using Sorcha.ServiceClients.Register;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Service.Credentials;
using Sorcha.Wallet.Service.Services.Implementation;
using Sorcha.Wallet.Service.Tests.Helpers;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 9: the REAL <see cref="InboundCredentialDetector"/> over the REAL <see cref="WalletManager"/>
/// opens a credential disclosure sealed with a v2 wrap, passing the recorded group id, wrap version and
/// recipient address through. Only the register transport is mocked.
/// </summary>
public class InboundCredentialDetectorWrapV2Tests
{
    private const string RegisterId = "register-wrap-v2";
    private const string TransactionId = "tx-wrap-v2";
    private const string GroupId = "9d0f6f1c2b3a4e5d6c7b8a9f0e1d2c3b4a5f6e7d8c9b0a1f2e3d4c5b6a7f8e9d";

    private readonly InMemoryWalletRepository _repository = new();
    private readonly Mock<IRegisterServiceClient> _register = new();
    private readonly Mock<ICredentialStore> _store = new();
    private readonly WalletManager _walletManager;
    private readonly InboundCredentialDetector _sut;

    public InboundCredentialDetectorWrapV2Tests()
    {
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(NullLogger<LocalEncryptionProvider>.Instance),
            crypto, new Sorcha.Cryptography.Utilities.WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        _walletManager = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance),
            new DelegationService(_repository, NullLogger<DelegationService>.Instance),
            _repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            Mock.Of<IRecoveryKeyService>());

        _sut = new InboundCredentialDetector(
            _register.Object,
            _walletManager,
            new SymmetricCrypto(),
            _store.Object,
            Mock.Of<Sorcha.Wallet.Service.Services.Interfaces.ICitizenInboxProjector>(),
            new InboundCredentialDetectorMetrics(new TestMeterFactory()),
            NullLogger<InboundCredentialDetector>.Instance);
    }

    [Fact]
    public async Task AV2WrappedCredentialDisclosure_IsOpened()
    {
        var (wallet, _) = await _walletManager.CreateWalletAsync("citizen", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        await ArrangeEnvelopeAsync(wallet.Address, recordedGroupId: GroupId, wrappedForGroupId: GroupId);

        var extract = await _sut.TryExtractAsync(wallet.Address, TransactionId, RegisterId, CancellationToken.None);

        extract.Should().NotBeNull("the detector passes the recorded wrap version and group id to the wallet");
        extract!.CredentialId.Should().Be("urn:uuid:wrap-v2-credential");
    }

    [Fact]
    public async Task AV2WrapLiftedIntoAnotherGroup_IsNotOpened()
    {
        // Research F10: a wrapped key copied into a group it was not made for does not open.
        var (wallet, _) = await _walletManager.CreateWalletAsync("citizen", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        await ArrangeEnvelopeAsync(wallet.Address, recordedGroupId: new string('e', 64), wrappedForGroupId: GroupId);

        var extract = await _sut.TryExtractAsync(wallet.Address, TransactionId, RegisterId, CancellationToken.None);

        extract.Should().BeNull();
        _store.Verify(s => s.StoreAsync(It.IsAny<CredentialEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task ArrangeEnvelopeAsync(string walletAddress, string recordedGroupId, string wrappedForGroupId)
    {
        var kem = (await _repository.GetEncryptionKeysAsync(walletAddress)).Single();
        var disclosure = JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, object>
        {
            ["/credential"] = new Dictionary<string, object?>
            {
                ["credentialId"] = "urn:uuid:wrap-v2-credential",
                ["credentialType"] = "TestCredential",
                ["issuerDid"] = "did:sorcha:org:issuer",
                ["subjectDid"] = $"did:sorcha:wallet:{walletAddress}",
                ["issuedAt"] = "2027-01-01T00:00:00+00:00",
                ["rawToken"] = "eyJ0.test.token",
                ["registerId"] = RegisterId
            }
        });

        var sealedGroup = (await new SymmetricCrypto().EncryptAsync(disclosure, EncryptionType.XCHACHA20_POLY1305)).Value!;
        var wrapped = PayloadKeyWrap.WrapV2(new PqcEncapsulationProvider(), Convert.FromBase64String(kem.PublicKey),
            sealedGroup.Key, wrappedForGroupId, walletAddress).Value!;

        // The ledger shape BuildEncryptedActionTransactionAsync writes (pinned in the Blueprint tests).
        var envelope = new
        {
            type = "action",
            contentEncoding = "encrypted",
            encryptedPayloads = new[]
            {
                new
                {
                    groupId = recordedGroupId,
                    ciphertext = Convert.ToBase64String(sealedGroup.Data),
                    nonce = Convert.ToBase64String(sealedGroup.IV),
                    encryptionAlgorithm = "XCHACHA20_POLY1305",
                    wrappedKeys = new[]
                    {
                        new { walletAddress, encryptedKey = Convert.ToBase64String(wrapped), algorithm = "ML_KEM_768", wrapVersion = 2, keyVersion = 1 }
                    }
                }
            }
        };

        _register.Setup(c => c.GetTransactionAsync(RegisterId, TransactionId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TransactionModel
            {
                Id = TransactionId,
                Payloads = [new PayloadModel { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope))) }],
            });
    }
}
