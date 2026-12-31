// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using NBitcoin;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;

namespace Sorcha.Cli.Commands;

/// <summary>
/// The genesis ceremony's purpose-key derivation: <c>mnemonic.DeriveExtKey().Derive(path)</c>, the
/// 32-byte scalar fed as the seed of the algorithm's key generation. The public keys it yields are
/// written into the system register's genesis roster.
/// </summary>
/// <remarks>
/// One home so the Wallet Service's stored purpose keys (SEC-016 D5 = A) can be pinned against THIS
/// code, not a re-implementation of it: a validator imported from its ceremony phrase must sign with
/// the roster's key, or dockets never seal.
/// </remarks>
public static class GenesisCeremonyKeyDerivation
{
    /// <summary>Derives the key the ceremony records for <paramref name="bip44Path"/>.</summary>
    /// <param name="mnemonic">The ceremony phrase.</param>
    /// <param name="bip44Path">The purpose key's BIP44 path, e.g. <c>m/44'/0'/0'/0/102</c>.</param>
    /// <param name="network">The algorithm.</param>
    /// <param name="crypto">The crypto module.</param>
    /// <param name="ct">Cancellation token.</param>
    /// <returns>The crypto module's result for the derived key set.</returns>
    public static Task<CryptoResult<KeySet>> DeriveAsync(
        Mnemonic mnemonic, string bip44Path, WalletNetworks network, CryptoModule crypto, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(mnemonic);
        ArgumentNullException.ThrowIfNull(crypto);

        var scalar = mnemonic.DeriveExtKey().Derive(new KeyPath(bip44Path)).PrivateKey.ToBytes();
        return crypto.GenerateKeySetAsync(network, seed: scalar, cancellationToken: ct);
    }
}
