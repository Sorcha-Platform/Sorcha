// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Enums;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// What an algorithm can be used for. A flags enum, because the classical curves (ED25519, NIST P-256)
/// and RSA-4096 both sign and wrap keys today, while the post-quantum algorithms do exactly one.
/// </summary>
[Flags]
public enum AlgorithmPurpose
{
    /// <summary>No purpose. Never assigned to a descriptor; passing it to
    /// <see cref="AlgorithmRegistry.RequirePurpose"/> is an error.</summary>
    None = 0,

    /// <summary>Produces and verifies signatures.</summary>
    Sign = 1,

    /// <summary>Wraps (encrypts) a payload key to a recipient public key, via
    /// <c>CryptoModule.EncryptAsync</c>. For ML-KEM-768 this is a true KEM; for the classical
    /// algorithms it is the existing ECIES / RSA-OAEP style wrap.</summary>
    KeyEncapsulation = 2
}

/// <summary>
/// Lifecycle status of an algorithm. The registry is the only place this is set (SEC-016 design §2).
/// </summary>
public enum AlgorithmStatus
{
    /// <summary>The default choice for new keys.</summary>
    Preferred,

    /// <summary>Supported for new keys and for verification.</summary>
    Acceptable,

    /// <summary>Still accepted, but new keys should not use it.</summary>
    Deprecated,

    /// <summary>Only existing signatures or ciphertexts may be verified or opened; no new use.</summary>
    LegacyVerifyOnly,

    /// <summary>Refused everywhere.</summary>
    Disabled
}

/// <summary>
/// Everything the platform knows about one algorithm: its <see cref="WalletNetworks"/> value, its
/// canonical name and accepted aliases, purpose, status and measured sizes.
/// Instances are created only by <see cref="AlgorithmRegistry"/>.
/// </summary>
public sealed class AlgorithmDescriptor
{
    internal AlgorithmDescriptor() { }

    /// <summary>
    /// The wallet network value. These byte values appear in ws1/ws2 addresses, so they are
    /// append-only and never renumbered.
    /// </summary>
    public required WalletNetworks Network { get; init; }

    /// <summary>
    /// The canonical name, exactly as <see cref="AlgorithmMapper.ToAlgorithmName"/> emits it
    /// (for example <c>"NISTP256"</c>, <c>"ML-DSA-65"</c>).
    /// </summary>
    public required string CanonicalName { get; init; }

    /// <summary>
    /// Every other spelling that resolves to this algorithm (case-insensitive), including the legacy
    /// spellings already written to ledgers, such as enum names with underscores. Does not repeat
    /// <see cref="CanonicalName"/>.
    /// </summary>
    public required IReadOnlyList<string> Aliases { get; init; }

    /// <summary>What the algorithm can be used for.</summary>
    public required AlgorithmPurpose Purpose { get; init; }

    /// <summary>Lifecycle status.</summary>
    public required AlgorithmStatus Status { get; init; }

    /// <summary>Public key length in bytes, as <c>CryptoModule.GenerateKeySetAsync</c> returns it.</summary>
    public required int PublicKeyBytes { get; init; }

    /// <summary>
    /// For a signing algorithm, the signature length in bytes from <c>CryptoModule.SignAsync</c>.
    /// For ML-KEM-768 (key encapsulation only), the raw KEM ciphertext length (1,088), which is
    /// NOT the length of a whole wrapped key; see <see cref="WrappedKeyBytes"/>.
    /// </summary>
    public required int SignatureOrCiphertextBytes { get; init; }

    /// <summary>
    /// Stored private key length in bytes, as <c>CryptoModule.GenerateKeySetAsync</c> returns it.
    /// For RSA-4096 this is a nominal figure: the key is DER-encoded and its length varies by a few
    /// bytes between keys (see <see cref="StoredPrivateKeyBytesIsNominal"/>).
    /// </summary>
    public required int StoredPrivateKeyBytes { get; init; }

    /// <summary>
    /// <c>true</c> when <see cref="StoredPrivateKeyBytes"/> is approximate (DER-encoded keys).
    /// </summary>
    public bool StoredPrivateKeyBytesIsNominal { get; init; }

    /// <summary>
    /// Length in bytes of <c>CryptoModule.EncryptAsync</c> output when wrapping a 32-byte payload
    /// key, or <c>null</c> for algorithms that cannot wrap.
    /// </summary>
    public int? WrappedKeyBytes { get; init; }

    /// <summary>
    /// <c>true</c> when the key can be re-derived from a recovery phrase (seeded key generation is
    /// deterministic). <c>false</c> for RSA-4096, which refuses a seed.
    /// </summary>
    public required bool RecoverableFromPhrase { get; init; }

    /// <inheritdoc />
    public override string ToString() => CanonicalName;
}
