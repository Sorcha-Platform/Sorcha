// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Contracts.Models;

/// <summary>
/// Immutable wire contract for the result of transaction signing.
/// </summary>
public sealed record SignTransactionResponse
{
    /// <summary>Base64-encoded digital signature.</summary>
    public required string Signature { get; init; }

    /// <summary>Address of the wallet that signed the transaction.</summary>
    public required string SignedBy { get; init; }

    /// <summary>Timestamp when the transaction was signed.</summary>
    public DateTime SignedAt { get; init; }

    /// <summary>Base64-encoded public key used for signing (derived key if derivation path was specified).</summary>
    public string? PublicKey { get; init; }

    /// <summary>
    /// The algorithm that produced <see cref="Signature"/> and that <see cref="PublicKey"/> belongs to,
    /// as its canonical registry name (<c>"ED25519"</c>, <c>"NISTP256"</c>, <c>"RSA4096"</c>,
    /// <c>"ML-DSA-65"</c>, <c>"SLH-DSA-128s"</c>, <c>"SLH-DSA-192s"</c>). For a derivation-path signature it
    /// is the derived key's algorithm. For a hybrid signature it is the classical half's algorithm, matching
    /// <see cref="PublicKey"/>; the PQC algorithm is inside the hybrid signature JSON.
    /// </summary>
    /// <remarks>
    /// Added in SEC-016 PR 2 (additive); <b>required since SEC-016 PR 10</b>. The Wallet Service always
    /// sets it, and deserialising a response without it throws (<c>required</c> is enforced by
    /// System.Text.Json), so a client can never fall back to a guess. Before this field existed, every
    /// caller guessed <c>"ED25519"</c> and mislabelled any other key.
    /// </remarks>
    public required string Algorithm { get; init; }
}
