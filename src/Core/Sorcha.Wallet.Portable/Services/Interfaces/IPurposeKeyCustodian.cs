// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.ValueObjects;

namespace Sorcha.Wallet.Core.Services.Interfaces;

/// <summary>
/// One purpose key a wallet holds: the <c>sorcha:*</c> context, the BIP44 path it resolves to, and
/// the algorithm the key is generated with.
/// </summary>
/// <param name="Context">The derivation context, e.g. <c>sorcha:docket-signing</c>.</param>
/// <param name="Path">The BIP44 path, e.g. <c>m/44'/0'/0'/0/102</c>.</param>
/// <param name="Algorithm">The key's algorithm (the wallet's, or a boundary co-key algorithm).</param>
public sealed record PurposeKeySpec(string Context, string Path, string Algorithm);

/// <summary>
/// Decides which purpose keys a wallet of a given algorithm holds, and with which algorithm each is
/// generated (SEC-016 D5 = A). The single answer to that question: derivation at creation and every
/// consumer read the same plan, so a context cannot be derived with one algorithm and read with
/// another.
/// </summary>
public interface IPurposeKeyPlan
{
    /// <summary>The purpose keys a wallet whose primary algorithm is <paramref name="walletAlgorithm"/> holds.</summary>
    /// <param name="walletAlgorithm">The wallet's primary algorithm.</param>
    /// <returns>One spec per context; contexts are unique.</returns>
    IReadOnlyList<PurposeKeySpec> For(string walletAlgorithm);
}

/// <summary>
/// A decrypted purpose key. The caller owns <see cref="PrivateKey"/> and must zero it after use.
/// </summary>
/// <param name="PrivateKey">The private key bytes, in the format the crypto module generated.</param>
/// <param name="PublicKey">The public key bytes.</param>
/// <param name="Algorithm">The key's algorithm, as stored.</param>
/// <param name="DerivationContext">The context the key was stored under.</param>
/// <param name="DerivationPath">The BIP44 path the context resolves to.</param>
public sealed record PurposeKeyMaterial(
    byte[] PrivateKey,
    byte[] PublicKey,
    string Algorithm,
    string DerivationContext,
    string DerivationPath);

/// <summary>
/// The public half of a stored purpose key. Reading it decrypts nothing.
/// </summary>
/// <param name="PublicKey">The public key bytes.</param>
/// <param name="Algorithm">The key's algorithm, as stored.</param>
/// <param name="DerivationContext">The context the key was stored under.</param>
/// <param name="DerivationPath">The BIP44 path the context resolves to.</param>
public sealed record PurposeKeyPublic(
    byte[] PublicKey,
    string Algorithm,
    string DerivationContext,
    string DerivationPath);

/// <summary>
/// Derives a wallet's purpose keys from its BIP39 seed while the recovery phrase is in hand, and
/// serves them afterwards from storage (SEC-016 decision D5 = A). It never keeps the seed and never
/// derives a purpose key from the wallet's primary key.
/// </summary>
public interface IPurposeKeyCustodian
{
    /// <summary>
    /// Derives every purpose key in the plan from <c>mnemonic.DeriveBip39Seed(passphrase)</c> and
    /// returns them encrypted under <paramref name="encryptionKeyId"/>. Nothing is persisted; the
    /// caller saves the rows with the wallet. The seed and every private key are zeroed.
    /// </summary>
    Task<IReadOnlyList<WalletDerivedKey>> DeriveAsync(
        string walletAddress,
        string walletAlgorithm,
        Mnemonic mnemonic,
        string? passphrase,
        string encryptionKeyId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and decrypts the stored key for a context (<c>sorcha:*</c>) or a raw BIP44 path.
    /// </summary>
    /// <exception cref="Sorcha.Wallet.Core.Exceptions.DerivedKeyNotFoundException">
    /// The wallet holds no key for it. Never answered with another key.
    /// </exception>
    Task<PurposeKeyMaterial> GetAsync(
        string walletAddress,
        string contextOrPath,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads the public half and algorithm of the stored key for a context or raw BIP44 path,
    /// without decrypting the private key. Use it for every read that does not sign.
    /// </summary>
    /// <exception cref="Sorcha.Wallet.Core.Exceptions.DerivedKeyNotFoundException">
    /// The wallet holds no key for it.
    /// </exception>
    Task<PurposeKeyPublic> GetPublicKeyAsync(
        string walletAddress,
        string contextOrPath,
        CancellationToken cancellationToken = default);
}
