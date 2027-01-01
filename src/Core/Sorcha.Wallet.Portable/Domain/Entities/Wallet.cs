// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Wallet.Core.Domain.Enums;

namespace Sorcha.Wallet.Core.Domain.Entities;

/// <summary>
/// Represents a cryptographic wallet with encrypted private keys
/// </summary>
public class Wallet
{
    /// <summary>
    /// Primary wallet address (public key hash)
    /// </summary>
    public required string Address { get; set; }

    /// <summary>
    /// Encrypted private key (AES-256-GCM)
    /// </summary>
    public required string EncryptedPrivateKey { get; set; }

    /// <summary>
    /// Reference to the encryption key used (Key Vault ID or local key identifier)
    /// </summary>
    public required string EncryptionKeyId { get; set; }

    /// <summary>
    /// Cryptographic algorithm (ED25519, SECP256K1, RSA)
    /// </summary>
    public required string Algorithm { get; set; }

    /// <summary>
    /// Owner subject identifier (user ID from auth system)
    /// </summary>
    public required string Owner { get; set; }

    /// <summary>
    /// Tenant identifier for multi-tenancy
    /// </summary>
    public required string Tenant { get; set; }

    /// <summary>
    /// Friendly name for the wallet
    /// </summary>
    public required string Name { get; set; }

    /// <summary>
    /// Optional description
    /// </summary>
    public string? Description { get; set; }

    /// <summary>
    /// Public key (base64 encoded)
    /// </summary>
    public string? PublicKey { get; set; }

    /// <summary>
    /// Custom metadata tags (key-value pairs)
    /// </summary>
    public Dictionary<string, string> Metadata { get; set; } = new();

    /// <summary>
    /// Custom tags (legacy - use Metadata instead)
    /// </summary>
    public Dictionary<string, string>? Tags { get; set; }

    /// <summary>
    /// Current wallet status
    /// </summary>
    public WalletStatus Status { get; set; } = WalletStatus.Active;

    /// <summary>
    /// Timestamp when wallet was created
    /// </summary>
    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Timestamp of last modification
    /// </summary>
    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Timestamp when wallet was last accessed
    /// </summary>
    public DateTime LastAccessedAt { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Timestamp when wallet was soft-deleted
    /// </summary>
    public DateTime? DeletedAt { get; set; }

    /// <summary>
    /// Derived addresses from this wallet
    /// </summary>
    public ICollection<WalletAddress> Addresses { get; set; } = new List<WalletAddress>();

    /// <summary>
    /// Access control entries (delegations)
    /// </summary>
    public ICollection<WalletAccess> Delegates { get; set; } = new List<WalletAccess>();

    /// <summary>
    /// Transaction history
    /// </summary>
    public ICollection<WalletTransaction> Transactions { get; set; } = new List<WalletTransaction>();

    /// <summary>
    /// Recovery key wraps for this wallet (one per enabled recovery path).
    /// </summary>
    public ICollection<RecoveryKeyWrap> RecoveryKeyWraps { get; set; } = new List<RecoveryKeyWrap>();

    /// <summary>
    /// Purpose keys derived from the BIP39 seed while the phrase was in hand (SEC-016 D5 = A).
    /// Populated for a new wallet before it is first saved, so the wallet and its keys are written
    /// together; read them through the repository, not this navigation, which is not loaded on reads.
    /// </summary>
    public ICollection<WalletDerivedKey> DerivedKeys { get; set; } = new List<WalletDerivedKey>();

    /// <summary>
    /// Envelope-encryption keys (slot 110, every version) derived while the phrase was in hand
    /// (SEC-016 design §3.1). Populated for a new wallet before it is first saved, so the wallet and
    /// its keys are written together; read them through the repository, not this navigation.
    /// </summary>
    public ICollection<WalletEncryptionKey> EncryptionKeys { get; set; } = new List<WalletEncryptionKey>();

    /// <summary>
    /// Master key encrypted with recovery key (AES-256-GCM, Base64).
    /// Null for wallets created before recovery feature.
    /// </summary>
    public string? EncryptedMasterKeyBlob { get; set; }

    /// <summary>
    /// Whether recovery key wraps exist for this wallet.
    /// </summary>
    public bool RecoveryEnabled { get; set; }

    /// <summary>How this wallet's signing keys are managed.</summary>
    public SigningMode SigningMode { get; set; } = SigningMode.Local;

    /// <summary>Cloud KMS key identifier. Null for Local wallets.</summary>
    public string? KmsKeyId { get; set; }

    /// <summary>FK to DerivedKeyRecord if this wallet was derived from an org master key. Null for standalone/legacy wallets.</summary>
    public Guid? DerivedKeyRecordId { get; set; }

    /// <summary>How the wallet's private key is managed (custodial, co-signed, self-custody).</summary>
    public CustodyMode CustodyMode { get; set; } = CustodyMode.Custodial;

    /// <summary>
    /// Whether this wallet is eligible to issue HAIP-facing credentials.
    /// When true and the primary algorithm is PQC, a classical co-key is
    /// derived under <c>sorcha:haip-issuer-signing</c>.
    /// </summary>
    public bool HaipIssuer { get; set; }

    /// <summary>
    /// Schema version for migrations
    /// </summary>
    public int Version { get; set; } = 1;

    /// <summary>
    /// Concurrency token for optimistic locking
    /// </summary>
    public byte[]? RowVersion { get; set; }
}
