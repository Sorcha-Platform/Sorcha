// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Wallet.Core.Domain.Enums;

namespace Sorcha.Wallet.Core.Domain.Entities;

/// <summary>
/// A wallet's envelope-encryption key (SEC-016 design §3.1): the ML-KEM-768 key that payload keys are
/// wrapped to, at context <c>sorcha:envelope-encryption</c> (slot 110), derived from the BIP39 seed
/// while the recovery phrase was in hand and stored encrypted as the primary key is.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why its own table, not a <see cref="WalletDerivedKey"/> row.</b> Every version of this key sits
/// at the same path (rotation puts the version in the HKDF info, never the path), and
/// <see cref="WalletDerivedKey"/> is unique per (wallet, path). It also has a lifecycle a purpose key
/// does not (<see cref="Status"/>), and a binding statement. Keeping it out of
/// <see cref="WalletDerivedKey"/> means sign-at-a-derivation-path can never reach it: the KEM key is
/// not a signing key, and no sign path reads this table.
/// </para>
/// <para>
/// <b>The binding statement is produced here, once.</b> At create / restore the primary signing key
/// is in hand, so it signs <c>EncryptionKeyBinding.ComputeDigest(address, algorithm, keyVersion,
/// publicKey)</c> under the binding's signing context (Ed25519ctx, or a FIPS 204 / 205 context) and
/// the signature is stored. Publishing reads the stored statement.
/// </para>
/// <para>
/// <b>Why the context matters.</b> The Wallet Service's general signing path signs ARBITRARY bytes with
/// a wallet's primary key for trusted service callers (service tokens bypass ownership), prehashed or
/// not. A binding signed as an ordinary signature over this digest would therefore be forgeable through
/// <c>POST /{address}/sign</c>: a service computes the digest for a KEM key of its choosing and asks for
/// it to be signed (SEC-016 PR 8 review, finding A; kept as a regression test). That path signs pure
/// Ed25519 and empty-context ML-DSA / SLH-DSA, so it can never produce a context signature. NIST P-256
/// has no context mode, so a P-256 wallet holds no envelope key at all.
/// </para>
/// </remarks>
public class WalletEncryptionKey
{
    /// <summary>Unique identifier.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK to <see cref="Wallet.Address"/>.</summary>
    public required string WalletAddress { get; set; }

    /// <summary>The KEM algorithm, canonical name (e.g. <c>ML-KEM-768</c>).</summary>
    public required string Algorithm { get; set; }

    /// <summary>The key version, 1 or more. Unique per wallet.</summary>
    public required int KeyVersion { get; set; }

    /// <summary>The BIP44 path (<c>m/44'/0'/0'/0/110</c> for every version).</summary>
    public required string DerivationPath { get; set; }

    /// <summary>Public key, base64.</summary>
    public required string PublicKey { get; set; }

    /// <summary>Private key encrypted as <see cref="Wallet.EncryptedPrivateKey"/> is (AES-256-GCM envelope).</summary>
    public required string EncryptedPrivateKey { get; set; }

    /// <summary>The encryption key the private key is encrypted under (this row's own value).</summary>
    public required string EncryptionKeyId { get; set; }

    /// <summary>
    /// The wallet's primary signing algorithm that signed <see cref="BindingSignature"/> (canonical name).
    /// </summary>
    public required string BindingSigningAlgorithm { get; set; }

    /// <summary>
    /// Base64 signature by the wallet's primary key over
    /// <c>EncryptionKeyBinding.ComputeDigest(WalletAddress, Algorithm, KeyVersion, PublicKey)</c>.
    /// </summary>
    public required string BindingSignature { get; set; }

    /// <summary>Lifecycle status.</summary>
    public EncryptionKeyStatus Status { get; set; } = EncryptionKeyStatus.Active;

    /// <summary>When the key was derived and stored.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Navigation to the owning wallet.</summary>
    public Wallet? Wallet { get; set; }
}
