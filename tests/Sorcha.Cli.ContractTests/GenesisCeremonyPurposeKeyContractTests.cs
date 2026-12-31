// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Sorcha.Cli.Commands;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Core.Encryption.Providers;
using Sorcha.Wallet.Core.Events.Publishers;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Core.Services.Interfaces;
using Sorcha.Wallet.Service.Services.Implementation;

namespace Sorcha.Cli.ContractTests;

/// <summary>
/// SEC-016 D5 = A: the purpose keys the Wallet Service stores at creation must be the keys the CLI
/// genesis ceremony writes into the roster for the same phrase. Both sides are the PRODUCTION code:
/// <see cref="GenesisCeremonyKeyDerivation"/> (what <c>sorcha system-register create</c> runs) and the
/// real <see cref="WalletManager"/> with <see cref="WalletServicePurposeKeyPlan"/>. Neither is re-derived
/// here. Create-equals-restore cannot catch a wrong seed input (both would be wrong together); this does.
/// </summary>
public class GenesisCeremonyPurposeKeyContractTests
{
    private sealed class NoRecoveryKeys : IRecoveryKeyService
    {
        public Task<byte[]> GenerateRecoveryKeyAsync(CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> WrapRecoveryKeyAsync(byte[] recoveryKey, byte[] recipientPublicKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> UnwrapRecoveryKeyAsync(string encryptedRecoveryKey, byte[] recipientPrivateKey, string algorithm, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<string> EncryptMasterKeyAsync(byte[] masterKey, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
        public Task<byte[]> DecryptMasterKeyAsync(string encryptedBlob, byte[] recoveryKey, CancellationToken cancellationToken = default) => throw new NotSupportedException();
    }

    [Theory]
    [InlineData(WalletNetworks.ED25519)]
    [InlineData(WalletNetworks.ML_DSA_65)]
    public async Task StoredLedgerKeys_AreTheGenesisCeremonysKeys(WalletNetworks network)
    {
        var repository = new InMemoryWalletRepository();
        var crypto = new CryptoModule();
        var kms = new KeyManagementService(
            new LocalEncryptionProvider(NullLogger<LocalEncryptionProvider>.Instance),
            crypto, new WalletUtilities(), NullLogger<KeyManagementService>.Instance);
        var manager = new WalletManager(
            kms,
            new TransactionService(crypto, new HashProvider(), NullLogger<TransactionService>.Instance),
            new DelegationService(repository, NullLogger<DelegationService>.Instance),
            repository,
            new InMemoryEventPublisher(NullLogger<InMemoryEventPublisher>.Instance),
            NullLogger<WalletManager>.Instance,
            new NoRecoveryKeys(),
            purposeKeyCustodian: new PurposeKeyCustodian(kms, repository, new WalletServicePurposeKeyPlan()));

        // Recovery-key generation failing is logged and tolerated by WalletManager.
        var (wallet, mnemonic) = await manager.CreateWalletAsync(
            "validator", AlgorithmMapper.ToAlgorithmName(network), "validator:v1", "system", wordCount: 24);
        var stored = (await repository.GetDerivedKeysAsync(wallet.Address)).ToDictionary(k => k.DerivationPath);

        foreach (var path in new[]
                 {
                     SorchaDerivationPaths.RegisterControlPath,
                     SorchaDerivationPaths.DocketSigningPath,
                     SorchaDerivationPaths.BlueprintPublishPath,
                 })
        {
            var ceremony = await GenesisCeremonyKeyDerivation.DeriveAsync(
                new NBitcoin.Mnemonic(mnemonic.Phrase), path, network, crypto);
            ceremony.IsSuccess.Should().BeTrue(ceremony.ErrorMessage);

            stored[path].PublicKey.Should().Be(Convert.ToBase64String(ceremony.Value.PublicKey.Key!),
                $"{network} {path}: the stored purpose key must be the genesis ceremony's key for the same phrase");
        }
    }
}
