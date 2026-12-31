// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using System.Text.Json.Serialization;
using Sorcha.Register.Models.Enums;

namespace Sorcha.Register.Models;

/// <summary>
/// Payload model for a Participant transaction. Stored as JSON within the transaction's payload field.
/// Represents a discoverable identity assertion published to a register.
/// </summary>
public class ParticipantRecord
{
    /// <summary>
    /// Immutable identity anchor — system-generated UUID on first publication,
    /// carried unchanged in all subsequent versions
    /// </summary>
    [JsonPropertyName("participantId")]
    public required string ParticipantId { get; init; }

    /// <summary>
    /// Organization publishing this participant (informational, can change across versions)
    /// </summary>
    [JsonPropertyName("organizationName")]
    public required string OrganizationName { get; init; }

    /// <summary>
    /// Published display name for this participant (informational, can change across versions)
    /// </summary>
    [JsonPropertyName("participantName")]
    public required string ParticipantName { get; init; }

    /// <summary>
    /// Lifecycle status of this participant version
    /// </summary>
    [JsonPropertyName("status")]
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public required ParticipantRecordStatus Status { get; init; }

    /// <summary>
    /// Version number — incremented on each update, highest wins
    /// </summary>
    [JsonPropertyName("version")]
    public required int Version { get; init; }

    /// <summary>
    /// Cryptographic addresses for this participant (1–10 entries required)
    /// </summary>
    [JsonPropertyName("addresses")]
    public required List<ParticipantAddress> Addresses { get; init; }

    /// <summary>
    /// Optional extensible metadata (description, links, capabilities)
    /// </summary>
    [JsonPropertyName("metadata")]
    public JsonElement? Metadata { get; init; }

    /// <summary>
    /// The participant-record schema this record follows: absent for v1 (every record written before
    /// SEC-016), <c>2</c> for <c>participant-record-v2</c>, whose address entries may carry an
    /// <see cref="ParticipantAddress.Encryption"/> block with a key-binding statement.
    /// </summary>
    /// <remarks>
    /// <b>Omit-when-null, deliberately.</b> This record is serialised into a signed ledger payload, so a
    /// property written as <c>null</c> would change the canonical bytes (and payload hash) of every v1
    /// record. Written last so a v1 record's bytes are exactly what they were.
    /// </remarks>
    [JsonPropertyName("schemaVersion")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SchemaVersion { get; init; }
}

/// <summary>
/// A cryptographic address entry within a participant record
/// </summary>
public class ParticipantAddress
{
    /// <summary>
    /// Wallet address string — unique per register across active participants
    /// </summary>
    [JsonPropertyName("walletAddress")]
    public required string WalletAddress { get; init; }

    /// <summary>
    /// Base64-encoded public key for this address
    /// </summary>
    [JsonPropertyName("publicKey")]
    public required string PublicKey { get; init; }

    /// <summary>
    /// Cryptographic algorithm identifier (ED25519, P-256, RSA-4096)
    /// </summary>
    [JsonPropertyName("algorithm")]
    public required string Algorithm { get; init; }

    /// <summary>
    /// Whether this is the primary/default address for the participant.
    /// If no address is marked primary, the first in the array is the default.
    /// </summary>
    [JsonPropertyName("primary")]
    public bool Primary { get; init; }

    /// <summary>
    /// The wallet's envelope-encryption (KEM) key and the statement binding it to
    /// <see cref="WalletAddress"/> (participant-record v2 only; SEC-016 design §3.2). Omitted when the
    /// wallet has none, and in every v1 record.
    /// </summary>
    [JsonPropertyName("encryption")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ParticipantEncryptionKey? Encryption { get; init; }
}

/// <summary>
/// A participant address's envelope-encryption key (participant-record v2; SEC-016 design §3.2).
/// </summary>
/// <remarks>
/// An encryption key cannot hash to the wallet address, so <see cref="Binding"/> is what ties it to the
/// wallet: the wallet's signing key (the address entry's <c>publicKey</c>) signed
/// <c>EncryptionKeyBinding.ComputeDigest(walletAddress, algorithm, keyVersion, publicKey)</c>. The
/// validator refuses a record whose binding does not verify, and senders use only a bound key.
/// </remarks>
public class ParticipantEncryptionKey
{
    /// <summary>The KEM algorithm, canonical name (e.g. <c>ML-KEM-768</c>).</summary>
    [JsonPropertyName("algorithm")]
    public required string Algorithm { get; init; }

    /// <summary>Base64 KEM public key.</summary>
    [JsonPropertyName("publicKey")]
    public required string PublicKey { get; init; }

    /// <summary>The encryption key version, 1 or more.</summary>
    [JsonPropertyName("keyVersion")]
    public required int KeyVersion { get; init; }

    /// <summary>Base64 signature by the wallet's signing key over the binding digest.</summary>
    [JsonPropertyName("binding")]
    public required string Binding { get; init; }
}
