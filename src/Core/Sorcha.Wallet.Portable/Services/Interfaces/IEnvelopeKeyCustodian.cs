// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Wallet.Core.Domain.Entities;
using Sorcha.Wallet.Core.Domain.ValueObjects;

namespace Sorcha.Wallet.Core.Services.Interfaces;

/// <summary>
/// A decrypted envelope-encryption private key. The caller owns <see cref="PrivateKey"/> and must zero
/// it after use.
/// </summary>
/// <param name="PrivateKey">The KEM private key bytes.</param>
/// <param name="Algorithm">The KEM algorithm (canonical name).</param>
/// <param name="KeyVersion">The key version.</param>
public sealed record EnvelopeKeyMaterial(byte[] PrivateKey, string Algorithm, int KeyVersion);

/// <summary>
/// The public half of a wallet's envelope-encryption key together with its binding statement: what a
/// participant record publishes. Reading it decrypts nothing.
/// </summary>
/// <param name="WalletAddress">The wallet (signing) address the key is bound to.</param>
/// <param name="Algorithm">The KEM algorithm (canonical name, e.g. <c>ML-KEM-768</c>).</param>
/// <param name="KeyVersion">The key version.</param>
/// <param name="PublicKey">The KEM public key.</param>
/// <param name="BindingSigningAlgorithm">The wallet's signing algorithm that signed the binding.</param>
/// <param name="BindingSignature">The wallet's signature over the binding digest.</param>
public sealed record EnvelopeKeyPublic(
    string WalletAddress,
    string Algorithm,
    int KeyVersion,
    byte[] PublicKey,
    string BindingSigningAlgorithm,
    byte[] BindingSignature);

/// <summary>
/// Derives a wallet's envelope-encryption (ML-KEM-768, <c>sorcha:envelope-encryption</c>, slot 110)
/// key from its BIP39 seed while the recovery phrase is in hand, signs its binding statement with the
/// wallet's primary key, and serves it from storage afterwards (SEC-016 design §3.1, D5 = A).
/// </summary>
/// <remarks>
/// Separate from <see cref="IPurposeKeyCustodian"/> by construction: purpose keys are signing keys
/// served to sign-at-a-derivation-path; this key never signs and no sign path can reach it.
/// </remarks>
public interface IEnvelopeKeyCustodian
{
    /// <summary>
    /// Derives the envelope-encryption key at <paramref name="keyVersion"/> from
    /// <c>mnemonic.DeriveBip39Seed(passphrase)</c>, encrypts it under <paramref name="encryptionKeyId"/>
    /// and signs its binding statement with <paramref name="walletPrivateKey"/>. Nothing is persisted.
    /// The seed and the KEM private key are zeroed; <paramref name="walletPrivateKey"/> is the caller's.
    /// </summary>
    /// <returns>
    /// The row to store, or <c>null</c> when the wallet cannot make a binding statement: a standalone
    /// ML-KEM-768 wallet (it cannot sign; its own key already is its encryption key) or a NIST P-256
    /// wallet (no context-signature mode; see <c>EncryptionKeyBinding.CanBind</c>).
    /// </returns>
    Task<WalletEncryptionKey?> DeriveAsync(
        string walletAddress,
        string walletAlgorithm,
        byte[] walletPrivateKey,
        Mnemonic mnemonic,
        string? passphrase,
        string encryptionKeyId,
        int keyVersion = 1,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Reads and decrypts the stored key at <paramref name="keyVersion"/>. A revoked key is refused.
    /// </summary>
    /// <exception cref="Sorcha.Wallet.Core.Exceptions.EncryptionKeyNotFoundException">
    /// The wallet holds no usable key at that version. Never answered with another key.
    /// </exception>
    Task<EnvelopeKeyMaterial> GetPrivateAsync(
        string walletAddress,
        int keyVersion,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// The wallet's active key, public half and binding statement, or <c>null</c> when it has none.
    /// </summary>
    Task<EnvelopeKeyPublic?> GetActiveAsync(
        string walletAddress,
        CancellationToken cancellationToken = default);
}
