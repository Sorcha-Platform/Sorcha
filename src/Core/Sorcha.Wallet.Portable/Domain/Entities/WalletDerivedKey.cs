// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Core.Domain.Entities;

/// <summary>
/// A purpose key of a wallet (a <c>sorcha:*</c> derivation context such as
/// <c>sorcha:docket-signing</c>), derived from the wallet's BIP39 seed while the recovery phrase was
/// in hand and stored encrypted, exactly as the wallet's primary key is (SEC-016 decision D5 = A).
/// </summary>
/// <remarks>
/// <para>
/// The service never keeps the seed, so a purpose key can only come from this table. Signing at a
/// derivation context reads the row; it never re-derives from the primary key ("the leaf"). That
/// re-derivation is what broke PQC wallets (research F2: an ML-DSA-65 private key is not a valid
/// BIP32 seed) and made a restored wallet's purpose keys differ from the original's (F3).
/// </para>
/// <para>
/// A context added after a wallet was created has no row until the phrase is entered again. A
/// missing row is a typed error naming the context, never a fallback to another key.
/// </para>
/// </remarks>
public class WalletDerivedKey
{
    /// <summary>Unique identifier.</summary>
    public Guid Id { get; set; } = Guid.NewGuid();

    /// <summary>FK to <see cref="Wallet.Address"/>.</summary>
    public required string WalletAddress { get; set; }

    /// <summary>The derivation context, e.g. <c>sorcha:docket-signing</c>. Unique per wallet.</summary>
    public required string DerivationContext { get; set; }

    /// <summary>The BIP44 path the context resolves to, e.g. <c>m/44'/0'/0'/0/102</c>. Unique per wallet.</summary>
    public required string DerivationPath { get; set; }

    /// <summary>The algorithm of this key. Not necessarily the wallet's (boundary co-keys are ES256).</summary>
    public required string Algorithm { get; set; }

    /// <summary>Public key, base64.</summary>
    public required string PublicKey { get; set; }

    /// <summary>Private key encrypted as <see cref="Wallet.EncryptedPrivateKey"/> is (AES-256-GCM envelope).</summary>
    public required string EncryptedPrivateKey { get; set; }

    /// <summary>
    /// The encryption key the private key is encrypted under. Set to the wallet's
    /// <see cref="Wallet.EncryptionKeyId"/> at creation, but it is this row's own value: re-keying the
    /// wallet does NOT re-key its derived keys. Nothing rotates them today; any rotation or recovery
    /// re-key must cover this table too.
    /// </summary>
    public required string EncryptionKeyId { get; set; }

    /// <summary>When the key was derived and stored.</summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>Navigation to the owning wallet.</summary>
    public Wallet? Wallet { get; set; }
}
