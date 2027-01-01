// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.ComponentModel.DataAnnotations;
using System.Text.Json.Serialization;

namespace Sorcha.Register.Models;

/// <summary>
/// Represents a signed transaction in a register with JSON-LD support
/// </summary>
public class TransactionModel
{
    /// <summary>
    /// JSON-LD context for semantic web integration
    /// </summary>
    [JsonPropertyName("@context")]
    public string? Context { get; set; } = "https://sorcha.dev/contexts/blockchain/v1.jsonld";

    /// <summary>
    /// JSON-LD type designation
    /// </summary>
    [JsonPropertyName("@type")]
    public string? Type { get; set; } = "Transaction";

    /// <summary>
    /// JSON-LD universal identifier (DID URI)
    /// Format: did:sorcha:register:{registerId}/tx/{txId}
    /// </summary>
    [JsonPropertyName("@id")]
    public string? Id { get; set; }

    /// <summary>
    /// Register identifier this transaction belongs to
    /// </summary>
    [Required]
    public string RegisterId { get; set; } = string.Empty;

    /// <summary>
    /// Transaction identifier (64 character hex hash)
    /// </summary>
    [Required]
    [StringLength(64, MinimumLength = 64)]
    public string TxId { get; set; } = string.Empty;

    /// <summary>
    /// Previous transaction ID for blockchain chain
    /// </summary>
    [StringLength(64, MinimumLength = 64)]
    public string PrevTxId { get; set; } = string.Empty;

    /// <summary>
    /// Docket number this transaction is sealed in
    /// </summary>
    public ulong? DocketNumber { get; set; }

    /// <summary>
    /// Transaction format version
    /// </summary>
    public uint Version { get; set; } = 1;

    /// <summary>
    /// Sender wallet address (Base58 encoded)
    /// </summary>
    [Required]
    public string SenderWallet { get; set; } = string.Empty;

    /// <summary>
    /// Recipient wallet addresses
    /// </summary>
    public IEnumerable<string> RecipientsWallets { get; set; } = Array.Empty<string>();

    /// <summary>
    /// Transaction timestamp (UTC)
    /// </summary>
    public DateTime TimeStamp { get; set; } = DateTime.UtcNow;

    /// <summary>
    /// Blueprint and workflow metadata
    /// </summary>
    public TransactionMetaData? MetaData { get; set; }

    /// <summary>
    /// Number of payloads in transaction
    /// </summary>
    public ulong PayloadCount { get; set; }

    /// <summary>
    /// Encrypted data payloads
    /// </summary>
    public PayloadModel[] Payloads { get; set; } = Array.Empty<PayloadModel>();

    /// <summary>
    /// Cryptographic signature of transaction
    /// </summary>
    [Required]
    public string Signature { get; set; } = string.Empty;

    /// <summary>
    /// Who signed: each signature with its algorithm and public key (SEC-016, research F1). The first
    /// entry is the sender's and carries the same bytes as <see cref="Signature"/>.
    /// </summary>
    /// <remarks>
    /// <para>
    /// Omit-when-null: absent on every document sealed before SEC-016 PR 10, which keeps their bytes
    /// unchanged. A legacy document is re-verified from <see cref="Signature"/> and, for a <c>ws1</c>
    /// sender, the key and algorithm the address itself encodes (network byte, never signature
    /// length: P-256 and Ed25519 signatures are both 64 bytes). A legacy <c>ws2</c> document cannot be
    /// re-verified, which is what this field fixes.
    /// </para>
    /// <para>
    /// Not an input to <see cref="TxId"/>, the Merkle leaf or the docket hash. A verifier must reject a
    /// document whose first entry disagrees with <see cref="Signature"/>.
    /// </para>
    /// </remarks>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<LedgerSignature>? Signatures { get; set; }

    /// <summary>
    /// Generates the DID URI for this transaction
    /// </summary>
    public string GenerateDidUri() => $"did:sorcha:register:{RegisterId}/tx/{TxId}";
}
