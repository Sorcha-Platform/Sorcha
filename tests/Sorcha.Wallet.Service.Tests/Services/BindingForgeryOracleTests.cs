// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Wallet.Core.Repositories.Implementation;
using Xunit;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 8 review, finding A — the binding-forgery oracle, kept as a permanent regression test.
/// </summary>
/// <remarks>
/// <para>
/// <c>POST /api/v1/wallets/{address}/sign</c> signs arbitrary bytes with the wallet's PRIMARY key,
/// prehashed or not, and service tokens bypass ownership. The probe: a service computes the binding
/// digest for the VICTIM's address and a KEM key of its own choosing, has the victim's wallet sign it
/// through that path (<see cref="Sorcha.Wallet.Core.Services.Implementation.WalletManager.SignTransactionWithAlgorithmAsync"/>,
/// exactly what the endpoint calls), and presents the result as a binding. Before the fix the verifier
/// returned <c>Valid</c>.
/// </para>
/// <para>
/// Every signing algorithm a wallet can hold is probed, both ways (prehashed digest; raw preimage, which
/// the path hashes to the same digest). None may verify. P-256 cannot bind at all.
/// </para>
/// </remarks>
public class BindingForgeryOracleTests
{
    public static TheoryData<string> WalletAlgorithms() => new()
    {
        "ED25519", "NISTP256", "ML-DSA-65", "SLH-DSA-128s", "SLH-DSA-192s",
    };

    [Theory]
    [MemberData(nameof(WalletAlgorithms))]
    public async Task TheGeneralSignPath_CannotProduceABindingForAKeyOfTheCallersChoice(string algorithm)
    {
        var repository = new InMemoryWalletRepository();
        var node = PurposeKeyCustodyTests.RealWalletManager(repository);
        var (victim, _) = await node.CreateWalletAsync("victim", algorithm, "owner-1", "tenant-1", wordCount: 12);
        var attackerKem = (await new CryptoModule().GenerateKeySetAsync(WalletNetworks.ML_KEM_768)).Value.PublicKey.Key!;

        var digest = EncryptionKeyBinding.ComputeDigest(victim.Address, "ML-KEM-768", 1, attackerKem);
        var preimage = EncryptionKeyBinding.ComputePreimage(victim.Address, "ML-KEM-768", 1, attackerKem);

        var prehashed = await node.SignTransactionWithAlgorithmAsync(victim.Address, digest, derivationPath: null, isPreHashed: true);
        var raw = await node.SignTransactionWithAlgorithmAsync(victim.Address, preimage, derivationPath: null, isPreHashed: false);

        foreach (var forged in new[] { prehashed.Signature, raw.Signature })
        {
            EncryptionKeyBinding.Verify(
                    victim.Address, victim.Algorithm, Convert.FromBase64String(victim.PublicKey!),
                    "ML-KEM-768", 1, attackerKem, forged)
                .Should().NotBe(EncryptionKeyBindingResult.Valid,
                    $"{algorithm}: a signature from the general sign path must never verify as a binding");
        }
    }
}
