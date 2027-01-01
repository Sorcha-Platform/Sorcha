// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Enums;

namespace Sorcha.TransactionHandler.Encryption.Models;

/// <summary>
/// A single disclosure group's encrypted payload with per-recipient wrapped keys.
/// Persisted on-chain as part of the transaction.
/// </summary>
public sealed class EncryptedPayloadGroup
{
    /// <summary>
    /// Deterministic SHA-256 hex hash of sorted disclosed field names.
    /// </summary>
    /// <remarks>
    /// Issue #1684 L1: this type previously also carried <c>DisclosedFields</c> — the plaintext list
    /// of field names for this group, published in the clear beside the ciphertext. It leaked the
    /// disclosure *shape* (which fields were withheld from which recipient, and to whom) to every
    /// reader of the transaction, including a SyncOnly replica party to nothing — and it was
    /// redundant: the field names are inside the ciphertext anyway, recoverable the moment a
    /// recipient decrypts their own group. Removed for newly written envelopes; already-sealed
    /// transactions keep the field forever (the ledger is immutable), but the group is still located
    /// by <see cref="WrappedKey.WalletAddress"/> alone on every read path, so decoding a legacy
    /// envelope is unaffected.
    /// </remarks>
    public required string GroupId { get; init; }

    /// <summary>
    /// Encrypted payload data (XChaCha20-Poly1305 or AES-256-GCM).
    /// </summary>
    public required byte[] Ciphertext { get; init; }

    /// <summary>
    /// Encryption nonce/IV (24 bytes for XChaCha20, 12 bytes for AES-GCM).
    /// </summary>
    public required byte[] Nonce { get; init; }

    /// <summary>
    /// Symmetric cipher used for payload encryption.
    /// </summary>
    /// <remarks>
    /// Issue #1695: this type previously also carried a <c>PlaintextHash</c> — an unsalted SHA-256
    /// over the group's plaintext, published in the clear beside the ciphertext. It was a
    /// confirmation oracle (anyone with ledger access could test a guessed plaintext without a key)
    /// and cryptographically redundant: <see cref="EncryptionAlgorithm"/> is an AEAD cipher whose
    /// authentication tag already guarantees integrity — tampered ciphertext fails to decrypt, a
    /// wrong key fails to decrypt. Removed for newly written envelopes; already-sealed transactions
    /// keep the field forever (the ledger is immutable), but nothing on the read path ever
    /// deserializes JSON into this type, so decoding a legacy envelope is unaffected.
    /// </remarks>
    public required EncryptionType EncryptionAlgorithm { get; init; }

    /// <summary>
    /// Per-recipient wrapped symmetric keys.
    /// </summary>
    public required WrappedKey[] WrappedKeys { get; init; }
}

/// <summary>
/// A symmetric key encrypted (wrapped) for a specific recipient.
/// </summary>
public sealed class WrappedKey
{
    /// <summary>
    /// Recipient's wallet address.
    /// </summary>
    public required string WalletAddress { get; init; }

    /// <summary>
    /// Symmetric key wrapped with recipient's public key.
    /// </summary>
    public required byte[] EncryptedKey { get; init; }

    /// <summary>
    /// Asymmetric algorithm used for wrapping.
    /// </summary>
    public required WalletNetworks Algorithm { get; init; }

    /// <summary>
    /// The wrap construction version (SEC-016 design §3.3). <c>2</c> for an ML-KEM-768 wrap bound to its
    /// group and recipient (<see cref="Sorcha.Cryptography.Core.PayloadKeyWrap"/>); null for a v1 wrap
    /// (classical, decrypt-only), which is serialised without the field so its bytes are unchanged.
    /// </summary>
    public int? WrapVersion { get; init; }

    /// <summary>
    /// The recipient's envelope-encryption key version the wrap was made to, when known. Null is
    /// serialised as absent, which readers take as version 1.
    /// </summary>
    public int? KeyVersion { get; init; }
}

/// <summary>
/// Intermediate grouping of recipients who share identical disclosure field sets.
/// Used during encryption pipeline (not persisted on-chain).
/// </summary>
public sealed class DisclosureGroup
{
    /// <summary>
    /// Deterministic SHA-256 hex hash of sorted field names.
    /// </summary>
    public required string GroupId { get; init; }

    /// <summary>
    /// Sorted JSON Pointer paths for this disclosure set.
    /// </summary>
    public required string[] DisclosedFields { get; init; }

    /// <summary>
    /// Disclosure-filtered payload data (plaintext, pre-encryption).
    /// </summary>
    public required Dictionary<string, object> FilteredPayload { get; init; }

    /// <summary>
    /// Recipients sharing this exact disclosure set.
    /// </summary>
    public required RecipientInfo[] Recipients { get; init; }
}

/// <summary>
/// Recipient with resolved public key for encryption.
/// </summary>
public sealed class RecipientInfo
{
    /// <summary>
    /// Recipient wallet address.
    /// </summary>
    public required string WalletAddress { get; init; }

    /// <summary>
    /// Resolved public key bytes.
    /// </summary>
    public required byte[] PublicKey { get; init; }

    /// <summary>
    /// Key algorithm.
    /// </summary>
    public required WalletNetworks Algorithm { get; init; }

    /// <summary>
    /// How the key was obtained.
    /// </summary>
    public required KeySource Source { get; init; }

    /// <summary>
    /// The envelope-encryption key version of <see cref="PublicKey"/>, when it is a bound KEM key whose
    /// version is known (the register resolver returns it). Recorded on the wrap.
    /// </summary>
    public int? KeyVersion { get; init; }

    /// <summary>
    /// Participant display name for UI progress events.
    /// Falls back to truncated wallet address when null.
    /// Uses <c>set</c> (not <c>init</c>) because it is populated post-construction
    /// by ActionExecutionService after key resolution.
    /// </summary>
    public string? DisplayName { get; set; }
}

/// <summary>
/// How a recipient's public key was obtained.
/// </summary>
public enum KeySource
{
    /// <summary>
    /// Resolved from register's published participant index.
    /// </summary>
    Register,

    /// <summary>
    /// Provided externally in the action submission request.
    /// </summary>
    External,

    /// <summary>
    /// Carried by the recipient's own earlier submission (Feature 137 holder keys), and verified to be
    /// the recipient wallet's own key (SEC-016 PR 9) before use.
    /// </summary>
    Carried
}

/// <summary>
/// Result of the encryption pipeline for a single transaction.
/// </summary>
public sealed class EncryptionResult
{
    /// <summary>
    /// Whether the encryption succeeded.
    /// </summary>
    public required bool Success { get; init; }

    /// <summary>
    /// Encrypted payload groups (one per unique disclosure field set).
    /// </summary>
    public EncryptedPayloadGroup[] Groups { get; init; } = [];

    /// <summary>
    /// Error message if encryption failed.
    /// </summary>
    public string? Error { get; init; }

    /// <summary>
    /// Wallet address of the recipient that caused a failure (if applicable).
    /// </summary>
    public string? FailedRecipient { get; init; }

    /// <summary>
    /// Recipients that were skipped because their public key could not be resolved
    /// and no external key was provided. Per FR-023, key resolution not-found is a warning, not an atomic failure.
    /// </summary>
    public List<string> SkippedRecipients { get; init; } = [];

    /// <summary>
    /// Per-recipient progress metadata for UI notification events.
    /// Populated during encryption for each recipient processed.
    /// </summary>
    public RecipientProgress[] RecipientProgressEntries { get; init; } = [];

    /// <summary>
    /// Creates a successful result.
    /// </summary>
    public static EncryptionResult Succeeded(EncryptedPayloadGroup[] groups, List<string>? skipped = null) =>
        new() { Success = true, Groups = groups, SkippedRecipients = skipped ?? [] };

    /// <summary>
    /// Creates a failure result.
    /// </summary>
    public static EncryptionResult Failed(string error, string? failedRecipient = null) =>
        new() { Success = false, Error = error, FailedRecipient = failedRecipient };
}

/// <summary>
/// String constants for recipient status values used across layers.
/// </summary>
public static class RecipientStatusValues
{
    public const string Waiting = "waiting";
    public const string Secured = "secured";
    public const string Failed = "failed";
}

/// <summary>
/// Per-recipient progress tracking during encryption.
/// </summary>
public sealed class RecipientProgress
{
    /// <summary>Recipient wallet address.</summary>
    public required string WalletAddress { get; init; }

    /// <summary>Participant display name (null = use truncated wallet).</summary>
    public string? DisplayName { get; init; }

    /// <summary>JSON Pointer paths disclosed to this recipient.</summary>
    public required string[] DisclosedFields { get; init; }

    /// <summary>Disclosure group this recipient belongs to.</summary>
    public required string GroupId { get; init; }

    /// <summary>Processing status.</summary>
    public required RecipientProgressStatus Status { get; init; }

    /// <summary>Error detail when Status is Failed.</summary>
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Processing status for a recipient during encryption.
/// </summary>
public enum RecipientProgressStatus
{
    /// <summary>Not yet processed (awaiting key wrapping).</summary>
    Waiting,

    /// <summary>Key successfully wrapped.</summary>
    Secured,

    /// <summary>Key wrapping failed.</summary>
    Failed
}
