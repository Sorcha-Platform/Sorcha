// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Register.Models;

/// <summary>
/// Who signed an on-register object, persisted so the object can be re-verified from the register's
/// own data: the algorithm, the public key and the signature (SEC-016, research F1, decision D3).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why it exists.</b> A sealed transaction used to persist only the signature bytes and the sender
/// address. A classical <c>ws1</c> address embeds the raw public key (and its network byte names the
/// algorithm), so an Ed25519 signature could be re-verified from a copy of the register. A
/// post-quantum <c>ws2</c> address is <c>SHA-256(network ‖ publicKey)</c>: the key cannot be recovered
/// from it, so an ML-DSA-65 transaction could not be verified at all. Persisting the key here closes
/// that gap; the key is still checked against the address by the verifier (it is evidence, not
/// authority).
/// </para>
/// <para>
/// <b>Outside every hash.</b> Neither <c>TransactionModel.Signatures</c> nor
/// <c>DocketHeader.ProposerSignature</c> is an input to the transaction id, the Merkle leaf
/// (<c>DocketHasher.ComputeTransactionHash(txId, payloadHash, timestamp)</c>) or the docket hash. It
/// cannot be: the signature is computed OVER <c>"{TxId}:{PayloadHash}"</c>. Both properties are
/// omit-when-null, so legacy documents serialise byte-identically (pinned by golden vectors).
/// </para>
/// <para>
/// Encodings: <see cref="PublicKey"/> and <see cref="Signature"/> are base64url (no padding), the form
/// the register already uses for <c>TransactionModel.Signature</c>. Readers should accept standard
/// base64 too.
/// </para>
/// </remarks>
public sealed class LedgerSignature
{
    /// <summary>
    /// The signature algorithm, as its canonical registry name (<c>"ED25519"</c>, <c>"NISTP256"</c>,
    /// <c>"RSA4096"</c>, <c>"ML-DSA-65"</c>, <c>"SLH-DSA-128s"</c>, <c>"SLH-DSA-192s"</c>). Reported by
    /// the Wallet Service on signing; never guessed.
    /// </summary>
    public string Algorithm { get; set; } = string.Empty;

    /// <summary>The signer's public key (base64url). For a derivation-path signature, the derived key.</summary>
    public string PublicKey { get; set; } = string.Empty;

    /// <summary>The signature bytes (base64url).</summary>
    public string Signature { get; set; } = string.Empty;
}
