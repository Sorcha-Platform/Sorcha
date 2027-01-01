// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors
using System.ComponentModel.DataAnnotations;

namespace Sorcha.Wallet.Service.Models;

/// <summary>
/// Request model for decrypting a payload
/// </summary>
public class DecryptPayloadRequest
{
    /// <summary>
    /// Base64-encoded encrypted payload
    /// </summary>
    [Required]
    public required string EncryptedPayload { get; set; }

    /// <summary>
    /// The algorithm the wrap RECORDS (<c>wrappedKeys[].algorithm</c>), any registry spelling
    /// (<c>ML_KEM_768</c>, <c>ML-KEM-768</c>, <c>ED25519</c>, …). It chooses the private key (SEC-016):
    /// a key-encapsulation algorithm opens with the wallet's envelope-encryption key, a signing
    /// algorithm with the wallet's own key. Omitted: the legacy path, the wallet's own key.
    /// </summary>
    public string? Algorithm { get; set; }

    /// <summary>
    /// The envelope-encryption key version the wrap was made to. Omitted means version 1. Ignored
    /// unless <see cref="Algorithm"/> is a key-encapsulation algorithm.
    /// </summary>
    public int? KeyVersion { get; set; }

    /// <summary>
    /// The wrap construction the wrap RECORDS (<c>wrappedKeys[].wrapVersion</c>, SEC-016 design §3.3).
    /// Omitted (or 1) means v1. <c>2</c> is an ML-KEM-768 wrap bound to its group and recipient, and
    /// needs <see cref="GroupId"/>. Any other value is refused (400).
    /// </summary>
    public int? WrapVersion { get; set; }

    /// <summary>
    /// The disclosure group the wrap belongs to (<c>encryptedPayloads[].groupId</c>), verbatim. Required
    /// for a v2 wrap, whose key is bound to it together with the route's wallet address, which must be
    /// the recorded <c>wrappedKeys[].walletAddress</c>. Not used for v1.
    /// </summary>
    public string? GroupId { get; set; }
}
