// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Domain;
using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.Enums;
using Sorcha.Wallet.Core.Domain.ValueObjects;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Xunit;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 8 (design §3.1): the slot-110 envelope-encryption key, driven through the real
/// <see cref="WalletManager"/>, <see cref="KeyManagementService"/>, <see cref="EnvelopeKeyCustodian"/>
/// and <see cref="CryptoModule"/>. No rule is re-created here: keys come out of the real create /
/// restore path and are used through the real decrypt path.
/// </summary>
public class EnvelopeEncryptionKeyTests
{
    /// <summary>The signing algorithms that can make a binding (context-signature schemes).</summary>
    public static TheoryData<WalletNetworks> PhraseBackedSigningAlgorithms() => new()
    {
        WalletNetworks.ED25519,
        WalletNetworks.ML_DSA_65,
        WalletNetworks.SLH_DSA_128s,
        WalletNetworks.SLH_DSA_192s,
    };

    private static WalletManager Node(InMemoryWalletRepository repository) =>
        PurposeKeyCustodyTests.RealWalletManager(repository);

    private static byte[] PayloadKey() => RandomNumberGenerator.GetBytes(32);

    // ── Creation stores a separate, bound key ─────────────────────────────────────────────────────

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task Create_StoresOneMlKem768KeyAtSlot110_SeparateFromEverySigningKey(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);
        var repository = new InMemoryWalletRepository();
        var (wallet, _) = await Node(repository).CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12);

        var keys = await repository.GetEncryptionKeysAsync(wallet.Address);

        keys.Should().ContainSingle("a new wallet holds exactly one envelope-encryption key, version 1");
        var key = keys[0];
        key.Algorithm.Should().Be("ML-KEM-768");
        key.KeyVersion.Should().Be(1);
        key.Status.Should().Be(EncryptionKeyStatus.Active);
        key.DerivationPath.Should().Be(SorchaDerivationPaths.EnvelopeEncryptionPath);
        Convert.FromBase64String(key.PublicKey).Should().HaveCount(1184, "an ML-KEM-768 public key is 1,184 bytes");

        // Separate by construction: not the primary key, and not any stored purpose (signing) key.
        key.PublicKey.Should().NotBe(wallet.PublicKey);
        (await repository.GetDerivedKeysAsync(wallet.Address))
            .Select(k => k.PublicKey).Should().NotContain(key.PublicKey);
    }

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task Create_TheStoredBindingVerifies_AgainstTheWalletsOwnSigningKey(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);
        var repository = new InMemoryWalletRepository();
        var (wallet, _) = await Node(repository).CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12);
        var key = (await repository.GetEncryptionKeysAsync(wallet.Address)).Single();

        var result = EncryptionKeyBinding.Verify(
            wallet.Address, key.BindingSigningAlgorithm, Convert.FromBase64String(wallet.PublicKey!),
            key.Algorithm, key.KeyVersion, Convert.FromBase64String(key.PublicKey), Convert.FromBase64String(key.BindingSignature));

        result.Should().Be(EncryptionKeyBindingResult.Valid, $"{algorithm}: the binding is signed by the primary key at creation");
        AlgorithmRegistry.Resolve(key.BindingSigningAlgorithm).Network.Should().Be(network);
    }

    [Fact]
    public async Task ANistP256Wallet_HoldsNoEnvelopeKey_BecauseItCannotMakeAnUnforgeableBinding()
    {
        // Review finding A: ECDSA has no context mode, and prehashed primary-key signing is open to
        // services, so a P-256 binding would be forgeable. Such a wallet gets no encryption key.
        var repository = new InMemoryWalletRepository();
        var (wallet, _) = await Node(repository).CreateWalletAsync("p256", "NISTP256", "owner-1", "tenant-1", wordCount: 12);

        (await repository.GetEncryptionKeysAsync(wallet.Address)).Should().BeEmpty();
    }

    [Fact]
    public async Task TheKemKey_CannotSign_ThroughAnyPath()
    {
        var repository = new InMemoryWalletRepository();
        var node = Node(repository);
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        // The sign path cannot reach the encryption key: it lives in its own table, not WalletDerivedKeys.
        var signAtSlot110 = () => node.SignTransactionWithAlgorithmAsync(
            wallet.Address, SHA256.HashData("x"u8.ToArray()), SorchaDerivationPaths.EnvelopeEncryption, isPreHashed: true);
        await signAtSlot110.Should().ThrowAsync<DerivedKeyNotFoundException>(
            "no sign-at-a-derivation-path request may be answered with the envelope-encryption key");

        // And the registry's purpose check refuses a KEM key as a signer.
        AlgorithmRegistry.TryResolveForSignature("ML-KEM-768", out _).Should().BeFalse();
        var kemAsSigner = () => EncryptionKeyBinding.Sign(
            wallet.Address, "ML-KEM-768", new byte[2400], "ML-KEM-768", 1, new byte[1184]);
        kemAsSigner.Should().Throw<ArgumentException>();
    }

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task CreateAndRestore_ProduceTheSameEncryptionKey_AndTheRestoredWalletDecryptsTheOriginalsWraps(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);
        var originalRepo = new InMemoryWalletRepository();
        var restoredRepo = new InMemoryWalletRepository();
        var (original, mnemonic) = await Node(originalRepo).CreateWalletAsync("o", algorithm, "owner-1", "tenant-1", wordCount: 12);
        var restoredNode = Node(restoredRepo);
        await restoredNode.RecoverWalletAsync(mnemonic, "r", algorithm, "owner-1", "tenant-1");

        var created = (await originalRepo.GetEncryptionKeysAsync(original.Address)).Single();
        var restored = (await restoredRepo.GetEncryptionKeysAsync(original.Address)).Single();
        restored.PublicKey.Should().Be(created.PublicKey, $"{algorithm}: the phrase restores the same KEM key (SC-004)");
        restored.KeyVersion.Should().Be(1);

        // Wrapped on the original's published key, opened on the restored node.
        var payloadKey = PayloadKey();
        var wrap = await new CryptoModule().EncryptAsync(
            payloadKey, (byte)WalletNetworks.ML_KEM_768, Convert.FromBase64String(created.PublicKey));
        wrap.IsSuccess.Should().BeTrue();

        var opened = await restoredNode.DecryptPayloadAsync(original.Address, wrap.Value!, "ML_KEM_768", keyVersion: null);
        opened.Should().Equal(payloadKey);
    }

    [Fact]
    public async Task Version1_IsExactlyTheExistingKemDerivation_AndVersion2Differs()
    {
        // Rotation (settled 2026-12-31): v1 keeps "Sorcha PQC key generation v1|ML-KEM-768" unchanged, so
        // the slot-110 v1 key IS the existing ML-KEM-768 derivation at that path; v2 appends "|kv2".
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(Mock.Of<ILogger<LocalEncryptionProvider>>()),
            new CryptoModule(), new WalletUtilities(), Mock.Of<ILogger<KeyManagementService>>());
        var seed = Mnemonic.Generate(12).DeriveBip39Seed(null);
        var path = new DerivationPath(SorchaDerivationPaths.EnvelopeEncryptionPath);

        var (_, existing) = await kms.DeriveKeyAtPathAsync(seed, path, "ML-KEM-768");
        var (_, v1) = await kms.DeriveEnvelopeKeyAtPathAsync(seed, path, keyVersion: 1);
        var (_, v2) = await kms.DeriveEnvelopeKeyAtPathAsync(seed, path, keyVersion: 2);
        var (_, v1Again) = await kms.DeriveEnvelopeKeyAtPathAsync(seed, path, keyVersion: 1);

        v1.Should().Equal(existing, "version 1 must not move: it is the info string every existing KEM key used");
        v1Again.Should().Equal(v1, "derivation is a function of the seed");
        v2.Should().NotEqual(v1, "a new key version is a new key at the same path");
    }

    // ── Decrypt routing ───────────────────────────────────────────────────────────────────────────

    [Theory]
    [InlineData("ML_KEM_768")]
    [InlineData("ML-KEM-768")]
    [InlineData("MLKEM768")]
    public async Task Decrypt_AKemWrap_OpensWithTheEnvelopeKey_UnderEveryLedgerSpelling(string recorded)
    {
        var repository = new InMemoryWalletRepository();
        var node = Node(repository);
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var kem = Convert.FromBase64String((await repository.GetEncryptionKeysAsync(wallet.Address)).Single().PublicKey);

        var payloadKey = PayloadKey();
        var wrap = await new CryptoModule().EncryptAsync(payloadKey, (byte)WalletNetworks.ML_KEM_768, kem);

        (await node.DecryptPayloadAsync(wallet.Address, wrap.Value!, recorded, keyVersion: 1)).Should().Equal(payloadKey);
    }

    [Fact]
    public async Task Decrypt_AKemWrap_WithoutTheRecordedAlgorithm_DoesNotOpen()
    {
        // The counterfactual: the algorithm is what routes the wrap to the right key. Absent, the
        // legacy path uses the Ed25519 key, which cannot open an ML-KEM wrap.
        var repository = new InMemoryWalletRepository();
        var node = Node(repository);
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var kem = Convert.FromBase64String((await repository.GetEncryptionKeysAsync(wallet.Address)).Single().PublicKey);
        var wrap = await new CryptoModule().EncryptAsync(PayloadKey(), (byte)WalletNetworks.ML_KEM_768, kem);

        var legacy = () => node.DecryptPayloadAsync(wallet.Address, wrap.Value!);
        await legacy.Should().ThrowAsync<Exception>();
    }

    [Theory]
    [InlineData("ED25519", "ED25519")]
    [InlineData("ED25519", null)]
    [InlineData("NISTP256", "NISTP256")]
    [InlineData("NISTP256", "P-256")]
    [InlineData("NISTP256", null)]
    public async Task Decrypt_ALegacySigningKeyWrap_StillOpensWithTheWalletsOwnKey(string walletAlgorithm, string? recorded)
    {
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", walletAlgorithm, "owner-1", "tenant-1", wordCount: 12);

        var payloadKey = PayloadKey();
        var network = AlgorithmRegistry.Resolve(walletAlgorithm).Network;
        var wrap = await new CryptoModule().EncryptAsync(payloadKey, (byte)network, Convert.FromBase64String(wallet.PublicKey!));
        wrap.IsSuccess.Should().BeTrue();

        (await node.DecryptPayloadAsync(wallet.Address, wrap.Value!, recorded, keyVersion: null))
            .Should().Equal(payloadKey, "wraps made before SEC-016 to the signing key must decrypt forever (FR-006)");
    }

    [Fact]
    public async Task Decrypt_ALegacyWrapRecordedUnderAnotherSigningAlgorithm_IsRefused()
    {
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.DecryptPayloadAsync(wallet.Address, new byte[80], "NISTP256", keyVersion: null);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("wrapAlgorithm");
    }

    [Theory]
    [InlineData("ED25519", "ED25519")]
    [InlineData("ED25519", null)]
    public async Task Decrypt_AKeyVersionOnANonKemWrap_IsRefused_NotIgnored(string walletAlgorithm, string? recorded)
    {
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", walletAlgorithm, "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.DecryptPayloadAsync(wallet.Address, new byte[80], recorded, keyVersion: 1);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("keyVersion");
    }

    [Theory]
    [InlineData("ML-DSA-65")]
    [InlineData("SLH-DSA-128s")]
    public async Task Decrypt_RecordedAsTheWalletsOwnSignatureAlgorithm_IsRefused(string algorithm)
    {
        // A signature-only algorithm cannot have wrapped anything: a typed refusal (400), not a 500.
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", algorithm, "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.DecryptPayloadAsync(wallet.Address, new byte[80], algorithm, keyVersion: null);

        (await act.Should().ThrowAsync<ArgumentException>()).Which.ParamName.Should().Be("wrapAlgorithm");
    }

    [Fact]
    public async Task Decrypt_AnUnknownRecordedAlgorithm_IsRefused_NeverDefaulted()
    {
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.DecryptPayloadAsync(wallet.Address, new byte[80], "X25519-SEALED", keyVersion: null);

        await act.Should().ThrowAsync<UnknownAlgorithmException>();
    }

    [Fact]
    public async Task Decrypt_AKemWrapToAVersionTheWalletDoesNotHold_IsATypedError()
    {
        var node = Node(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.DecryptPayloadAsync(wallet.Address, new byte[1200], "ML-KEM-768", keyVersion: 2);

        (await act.Should().ThrowAsync<EncryptionKeyNotFoundException>()).Which.KeyVersion.Should().Be(2);
    }

    [Fact]
    public async Task StandaloneMlKemWallet_HoldsNoSlot110Key_AndItsKemWrapsOpenWithItsOwnKey()
    {
        // A standalone ML-KEM-768 wallet cannot sign, so it cannot sign a binding; its own key is
        // already an encryption key. Its wraps (recorded ML_KEM_768) keep opening with that key.
        var repository = new InMemoryWalletRepository();
        var node = Node(repository);
        var (wallet, _) = await node.CreateWalletAsync("kem", "ML-KEM-768", "owner-1", "tenant-1", wordCount: 12);

        (await repository.GetEncryptionKeysAsync(wallet.Address)).Should().BeEmpty();

        var payloadKey = PayloadKey();
        var wrap = await new CryptoModule().EncryptAsync(
            payloadKey, (byte)WalletNetworks.ML_KEM_768, Convert.FromBase64String(wallet.PublicKey!));
        (await node.DecryptPayloadAsync(wallet.Address, wrap.Value!, "ML_KEM_768", keyVersion: null)).Should().Equal(payloadKey);
    }

    [Fact]
    public async Task RecoveringASoftDeletedWalletWithNoKey_StoresTheEncryptionKey()
    {
        var repository = new InMemoryWalletRepository();
        var node = Node(repository);
        var (wallet, mnemonic) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var expected = (await repository.GetEncryptionKeysAsync(wallet.Address)).Single().PublicKey;

        // A wallet created before PR 8: soft-deleted, holding its purpose keys but no encryption key.
        var stored = await repository.GetByAddressAsync(wallet.Address, false, false, false);
        stored!.Status = WalletStatus.Deleted;
        stored.DeletedAt = DateTime.UtcNow;
        stored.DerivedKeys = (await repository.GetDerivedKeysAsync(wallet.Address)).ToList();
        stored.EncryptionKeys = new List<WalletEncryptionKey>();
        var bare = new InMemoryWalletRepository();
        await bare.AddAsync(stored);
        (await bare.GetEncryptionKeysAsync(wallet.Address)).Should().BeEmpty("the precondition");

        await Node(bare).RecoverWalletAsync(mnemonic, "w", "ED25519", "owner-1", "tenant-1");

        (await bare.GetEncryptionKeysAsync(wallet.Address)).Should().ContainSingle()
            .Which.PublicKey.Should().Be(expected, "re-entering the phrase gives a pre-PR-8 wallet its key");
    }
}
