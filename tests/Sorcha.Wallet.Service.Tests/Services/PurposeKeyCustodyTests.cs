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
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Exceptions;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;
using NBitcoinKeyPath = NBitcoin.KeyPath;
using NBitcoinMnemonic = NBitcoin.Mnemonic;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 research F2 and F3, driven through the real <see cref="WalletManager"/>,
/// <see cref="KeyManagementService"/> and <see cref="CryptoModule"/>. Nothing here re-creates the
/// derivation rule: every key comes out of the wallet's own sign path.
/// </summary>
/// <remarks>
/// <para>
/// <b>F3</b>: a wallet and its copy restored from the same recovery phrase must sign at a purpose
/// context with the SAME key. A recovered organisation whose slot-100 governance key differs from the
/// one in the roster can no longer govern, and a re-imported validator whose slot-102 key differs can
/// no longer seal dockets. Nothing throws in either case.
/// </para>
/// <para>
/// <b>F2</b>: a wallet whose primary private key is longer than a BIP32 seed (ML-DSA-65's 4,032-byte
/// key, SLH-DSA-192s's 96 bytes) must still be able to sign at a purpose context.
/// </para>
/// <para>
/// The two wallets live in separate repositories on purpose: a restore happens on another node or in
/// another process, with nothing shared but the phrase.
/// </para>
/// </remarks>
public class PurposeKeyCustodyTests
{
    public static TheoryData<WalletNetworks> PhraseBackedSigningAlgorithms() => new()
    {
        WalletNetworks.ED25519,
        WalletNetworks.NISTP256,
        WalletNetworks.ML_DSA_65,
        WalletNetworks.SLH_DSA_128s,
        WalletNetworks.SLH_DSA_192s,
    };

    public static TheoryData<string> WalletAlgorithmContexts() => new()
    {
        SorchaDerivationPaths.RegisterAttestation,
        SorchaDerivationPaths.RegisterControl,
        SorchaDerivationPaths.DocketSigning,
        SorchaDerivationPaths.BlueprintPublish,
    };

    /// <summary>
    /// The real create / restore / sign path. <paramref name="plan"/> null means WalletManager's own
    /// default (the ledger contexts only); the Wallet Service registers <see cref="WalletServicePurposeKeyPlan"/>.
    /// </summary>
    internal static WalletManager RealWalletManager(InMemoryWalletRepository repository, IPurposeKeyPlan? plan = null)
    {
        var crypto = new CryptoModule();
        var encryption = new LocalEncryptionProvider(Mock.Of<ILogger<LocalEncryptionProvider>>());
        var kms = new KeyManagementService(encryption, crypto, new WalletUtilities(), Mock.Of<ILogger<KeyManagementService>>());
        var custodian = plan is null ? null : new PurposeKeyCustodian(kms, repository, plan);
        return new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), Mock.Of<ILogger<TransactionService>>()),
            new DelegationService(repository, Mock.Of<ILogger<DelegationService>>()),
            repository,
            new InMemoryEventPublisher(Mock.Of<ILogger<InMemoryEventPublisher>>()),
            Mock.Of<ILogger<WalletManager>>(),
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: custodian);
    }

    /// <summary>
    /// A real WalletManager and the real custodian it uses, sharing one key-management instance (the
    /// local encryption provider's keys live in that instance), with the Wallet Service plan.
    /// </summary>
    internal static (WalletManager Manager, PurposeKeyCustodian Custodian, KeyManagementService KeyManagement)
        RealWalletServiceStack(InMemoryWalletRepository repository)
    {
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(Mock.Of<ILogger<LocalEncryptionProvider>>()),
            crypto, new WalletUtilities(), Mock.Of<ILogger<KeyManagementService>>());
        var custodian = new PurposeKeyCustodian(kms, repository, new WalletServicePurposeKeyPlan());
        var manager = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), Mock.Of<ILogger<TransactionService>>()),
            new DelegationService(repository, Mock.Of<ILogger<DelegationService>>()),
            repository,
            new InMemoryEventPublisher(Mock.Of<ILogger<InMemoryEventPublisher>>()),
            Mock.Of<ILogger<WalletManager>>(),
            Mock.Of<IRecoveryKeyService>(),
            purposeKeyCustodian: custodian);
        return (manager, custodian, kms);
    }

    private static byte[] Digest() => SHA256.HashData("SEC-016 PR 7"u8.ToArray());

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task F3_OriginalAndRestoredWallet_SignAtDocketSigning_WithTheSameKey(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);

        var originalNode = RealWalletManager(new InMemoryWalletRepository());
        var (original, mnemonic) = await originalNode.CreateWalletAsync(
            "original", algorithm, owner: "owner-1", tenant: "tenant-1", wordCount: 12);

        var restoredNode = RealWalletManager(new InMemoryWalletRepository());
        var restored = await restoredNode.RecoverWalletAsync(
            mnemonic, "restored", algorithm, "owner-1", "tenant-1");
        restored.Address.Should().Be(original.Address, "the precondition: the phrase restores the same wallet");

        var fromOriginal = await originalNode.SignTransactionWithAlgorithmAsync(
            original.Address, Digest(), SorchaDerivationPaths.DocketSigning, isPreHashed: true);
        var fromRestored = await restoredNode.SignTransactionWithAlgorithmAsync(
            restored.Address, Digest(), SorchaDerivationPaths.DocketSigning, isPreHashed: true);

        fromRestored.PublicKey.Should().Equal(fromOriginal.PublicKey,
            $"{algorithm}: a wallet restored from its phrase must sign at sorcha:docket-signing with the key the " +
            "original signed with, or a re-imported validator drops off its own roster and dockets stop sealing");
    }

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task F2_ANormallyCreatedWallet_SignsAtAPurposeContext_AndTheSignatureVerifies(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);
        var node = RealWalletManager(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync(
            "normal", algorithm, owner: "owner-1", tenant: "tenant-1", wordCount: 12);

        var signed = await node.SignTransactionWithAlgorithmAsync(
            wallet.Address, Digest(), SorchaDerivationPaths.DocketSigning, isPreHashed: true);

        var verified = await new CryptoModule().VerifyAsync(signed.Signature, Digest(), (byte)network, signed.PublicKey);
        verified.Should().Be(CryptoStatus.Success,
            $"{algorithm}: the purpose-key signature must verify with the real crypto module");
        signed.PublicKey.Should().NotEqual(Convert.FromBase64String(wallet.PublicKey!),
            "a purpose key is a different key from the wallet's primary key");
    }

    // ── D5 = A: what is stored, and that it is what both create and restore store ────────────────

    [Theory]
    [MemberData(nameof(PhraseBackedSigningAlgorithms))]
    public async Task CreateAndRestore_StoreTheSameContexts_WithIdenticalPublicKeys(WalletNetworks network)
    {
        var algorithm = AlgorithmMapper.ToAlgorithmName(network);
        var originalRepo = new InMemoryWalletRepository();
        var restoredRepo = new InMemoryWalletRepository();
        var plan = new WalletServicePurposeKeyPlan();

        var (original, mnemonic) = await RealWalletManager(originalRepo, plan).CreateWalletAsync(
            "original", algorithm, "owner-1", "tenant-1", wordCount: 12);
        await RealWalletManager(restoredRepo, plan).RecoverWalletAsync(
            mnemonic, "restored", algorithm, "owner-1", "tenant-1");

        var created = await originalRepo.GetDerivedKeysAsync(original.Address);
        var restored = await restoredRepo.GetDerivedKeysAsync(original.Address);

        created.Select(k => k.DerivationContext).Should().BeEquivalentTo(
            plan.For(algorithm).Select(p => p.Context),
            "every context in the plan is stored at creation");
        restored.Select(k => (k.DerivationContext, k.DerivationPath, k.Algorithm, k.PublicKey))
            .Should().BeEquivalentTo(
                created.Select(k => (k.DerivationContext, k.DerivationPath, k.Algorithm, k.PublicKey)),
                $"{algorithm}: create and restore must store the same key for every context (F3)");
    }

    [Fact]
    public async Task StoredLedgerKeys_MatchTheGenesisCeremonyChain()
    {
        // Create-equals-restore would also pass if BOTH derived from the wrong input. This anchors the
        // input: the CLI genesis ceremony derives mnemonic.DeriveExtKey().Derive(path) (the 64-byte BIP39
        // seed, one HMAC) and writes that public key into the roster. A validator imported from its
        // ceremony phrase must sign with exactly that key, or dockets never seal.
        var repository = new InMemoryWalletRepository();
        var (wallet, mnemonic) = await RealWalletManager(repository, new WalletServicePurposeKeyPlan())
            .CreateWalletAsync("validator", "ED25519", "validator:v1", "system", wordCount: 24);
        var stored = (await repository.GetDerivedKeysAsync(wallet.Address)).ToDictionary(k => k.DerivationPath);

        var ceremonyMaster = new NBitcoinMnemonic(mnemonic.Phrase).DeriveExtKey();
        foreach (var path in new[] { "m/44'/0'/0'/0/101", "m/44'/0'/0'/0/102", "m/44'/0'/0'/0/103" })
        {
            var scalar = ceremonyMaster.Derive(new NBitcoinKeyPath(path)).PrivateKey.ToBytes();
            var ceremonyKey = (await new CryptoModule().GenerateKeySetAsync(WalletNetworks.ED25519, seed: scalar)).Value!;

            stored[path].PublicKey.Should().Be(Convert.ToBase64String(ceremonyKey.PublicKey.Key!),
                $"{path}: the stored purpose key must be the genesis ceremony's key for the same phrase");
        }
    }

    [Theory]
    [MemberData(nameof(WalletAlgorithmContexts))]
    public async Task MlDsa65Wallet_SignsAtEveryLedgerContext(string context)
    {
        var node = RealWalletManager(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("pqc", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);

        var signed = await node.SignTransactionWithAlgorithmAsync(wallet.Address, Digest(), context, isPreHashed: true);

        signed.Algorithm.Should().Be("ML-DSA-65");
        (await new CryptoModule().VerifyAsync(signed.Signature, Digest(), (byte)WalletNetworks.ML_DSA_65, signed.PublicKey))
            .Should().Be(CryptoStatus.Success, $"{context}: an ML-DSA-65 wallet's purpose-key signature must verify");
    }

    [Fact]
    public async Task ACoKeyContext_SignsWithTheStoredKeysOwnAlgorithm_NotTheWallets()
    {
        // The HAIP co-key of an ML-DSA-65 wallet is ES256. Signing at it must sign with, and report,
        // that key's algorithm. Reporting the wallet's would label a P-256 signature ML-DSA-65.
        var node = RealWalletManager(new InMemoryWalletRepository(), new WalletServicePurposeKeyPlan());
        var (wallet, _) = await node.CreateWalletAsync("pqc", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);

        var signed = await node.SignTransactionWithAlgorithmAsync(
            wallet.Address, Digest(), SorchaDerivationPaths.HaipIssuerSigning, isPreHashed: true);

        signed.Algorithm.Should().Be(AlgorithmRegistry.Resolve(WalletNetworks.NISTP256).CanonicalName);
        (await new CryptoModule().VerifyAsync(signed.Signature, Digest(), (byte)WalletNetworks.NISTP256, signed.PublicKey))
            .Should().Be(CryptoStatus.Success);
    }

    [Fact]
    public async Task ARawBip44Path_FindsTheKeyItsContextStored()
    {
        var node = RealWalletManager(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var byContext = await node.SignTransactionWithAlgorithmAsync(wallet.Address, Digest(), SorchaDerivationPaths.DocketSigning, isPreHashed: true);
        var byPath = await node.SignTransactionWithAlgorithmAsync(wallet.Address, Digest(), SorchaDerivationPaths.DocketSigningPath, isPreHashed: true);

        byPath.PublicKey.Should().Equal(byContext.PublicKey);
    }

    [Theory]
    [InlineData("sorcha:citizen-holder")]   // a context this wallet's plan did not include
    [InlineData("m/44'/0'/0'/0/5")]         // an arbitrary path: nothing is ever derived on demand
    public async Task AContextTheWalletHoldsNoKeyFor_IsATypedErrorNamingIt_NeverAnotherKey(string requested)
    {
        // WalletManager's default plan stores the ledger contexts only.
        var node = RealWalletManager(new InMemoryWalletRepository());
        var (wallet, _) = await node.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);

        var act = () => node.SignTransactionWithAlgorithmAsync(wallet.Address, Digest(), requested, isPreHashed: true);

        var thrown = (await act.Should().ThrowAsync<DerivedKeyNotFoundException>()).Which;
        thrown.DerivationContext.Should().Be(requested);
        thrown.WalletAddress.Should().Be(wallet.Address);
        thrown.Message.Should().Contain(requested);
    }

    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    public async Task Restore_PersistsNoSeed(string algorithm)
    {
        var repository = new InMemoryWalletRepository();
        var (created, mnemonic) = await RealWalletManager(new InMemoryWalletRepository())
            .CreateWalletAsync("original", algorithm, "owner-1", "tenant-1", wordCount: 12);

        await RealWalletManager(repository).RecoverWalletAsync(mnemonic, "restored", algorithm, "owner-1", "tenant-1");

        // Read back through the repository (whose clone keeps every persisted field), not the returned entity.
        var persisted = await repository.GetByAddressAsync(created.Address);
        persisted.Should().NotBeNull();
        persisted!.EncryptedMasterKeyBlob.Should().BeNull("D5 = A: the service keeps no seed for a restored wallet");
        (await repository.GetDerivedKeysAsync(created.Address)).Should().NotBeEmpty();
    }

    [Fact]
    public async Task ReEnteringThePhrase_ForASoftDeletedWallet_AddsOnlyTheMissingContexts()
    {
        // The documented cost of D5 = A: a context added after a wallet was created needs the phrase
        // again. Reactivating a soft-deleted wallet from its phrase is that path. Keys it already holds
        // must not change.
        var repository = new InMemoryWalletRepository();
        var ledgerOnly = RealWalletManager(repository);
        var (wallet, mnemonic) = await ledgerOnly.CreateWalletAsync("w", "ED25519", "owner-1", "tenant-1", wordCount: 12);
        var before = (await repository.GetDerivedKeysAsync(wallet.Address)).ToDictionary(k => k.DerivationContext);
        before.Keys.Should().NotContain(SorchaDerivationPaths.CitizenHolder);
        await ledgerOnly.DeleteWalletAsync(wallet.Address);

        await RealWalletManager(repository, new WalletServicePurposeKeyPlan())
            .RecoverWalletAsync(mnemonic, "w", "ED25519", "owner-1", "tenant-1");

        var after = (await repository.GetDerivedKeysAsync(wallet.Address)).ToDictionary(k => k.DerivationContext);
        after.Keys.Should().BeEquivalentTo(new WalletServicePurposeKeyPlan().For("ED25519").Select(p => p.Context));
        foreach (var (context, key) in before)
        {
            after[context].Id.Should().Be(key.Id, $"{context} was already held and must be left untouched");
            after[context].PublicKey.Should().Be(key.PublicKey);
        }
    }

    [Fact]
    public void WalletServicePlan_KeepsEachContextsAlgorithm()
    {
        var plan = new WalletServicePurposeKeyPlan();

        var pqc = plan.For("ML-DSA-65").ToDictionary(p => p.Context, p => p.Algorithm);
        pqc.Should().BeEquivalentTo(new Dictionary<string, string>
        {
            [SorchaDerivationPaths.RegisterAttestation] = "ML-DSA-65",
            [SorchaDerivationPaths.RegisterControl] = "ML-DSA-65",
            [SorchaDerivationPaths.DocketSigning] = "ML-DSA-65",
            [SorchaDerivationPaths.BlueprintPublish] = "ML-DSA-65",
            [SorchaDerivationPaths.CredentialHolderBinding] = "ES256",
            [SorchaDerivationPaths.HaipIssuerSigning] = "ES256",
            [SorchaDerivationPaths.CitizenHolder] = "ES256",
            [SorchaDerivationPaths.CitizenStatusSigning] = "ES256",
        });

        var classical = plan.For("ED25519").ToDictionary(p => p.Context, p => p.Algorithm);
        classical[SorchaDerivationPaths.CredentialHolderBinding].Should().Be("ED25519");
        classical[SorchaDerivationPaths.CitizenHolder].Should().Be("ED25519");
        classical[SorchaDerivationPaths.CitizenStatusSigning].Should().Be("ED25519");
        classical[SorchaDerivationPaths.HaipIssuerSigning].Should().Be("ES256",
            "OrgIssuerCertKeyService binds an ES256 co-key for an Ed25519 org");
        classical.Keys.Should().NotContain(SorchaDerivationPaths.PersonaVault, "slot 104 is HKDF from the primary key, not a BIP32 key");
    }
}
