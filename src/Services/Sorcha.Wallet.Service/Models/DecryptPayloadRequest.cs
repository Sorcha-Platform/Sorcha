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
}
