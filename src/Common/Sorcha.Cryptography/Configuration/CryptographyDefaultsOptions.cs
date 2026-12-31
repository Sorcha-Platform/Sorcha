// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Utilities;

namespace Sorcha.Cryptography.Configuration;

/// <summary>
/// The algorithms the platform uses for NEW keys, bound from the <c>Cryptography</c> configuration
/// section (SEC-016 design §2). Nothing else may hard-code a default algorithm for a new key.
/// </summary>
/// <remarks>
/// <para>
/// Both values are validated at host startup by <see cref="CryptographyDefaultsValidator"/>: an
/// unknown name, the wrong purpose, or a status other than <see cref="AlgorithmStatus.Preferred"/> /
/// <see cref="AlgorithmStatus.Acceptable"/> fails the host.
/// </para>
/// <para>
/// Phase 1 keeps today's behaviour: Ed25519 for signing, and no single encryption default.
/// Phase 3 (SEC-016 PR 12) sets <c>ML-DSA-65</c> and <c>ML-KEM-768</c>.
/// </para>
/// </remarks>
public sealed class CryptographyDefaultsOptions
{
    /// <summary>The configuration section these options bind from.</summary>
    public const string SectionName = "Cryptography";

    /// <summary>Today's signing default, kept until SEC-016 PR 12 flips it to ML-DSA-65.</summary>
    public const string Phase1SigningAlgorithm = "ED25519";

    /// <summary>
    /// The signing algorithm for new keys: system, validator, organisation, sandbox and rehearsal
    /// wallets, and organisation master and derived keys. A registry name or alias
    /// (<see cref="AlgorithmRegistry"/>). Default <c>"ED25519"</c>.
    /// </summary>
    public string DefaultSigningAlgorithm { get; set; } = Phase1SigningAlgorithm;

    /// <summary>
    /// The key-encapsulation algorithm for new encryption keys, or <c>null</c>.
    /// </summary>
    /// <remarks>
    /// <c>null</c> (or empty, which is how a JSON <c>null</c> or an empty environment variable arrives)
    /// is today's behaviour: there is no single encryption default, because every payload
    /// key is wrapped to each recipient's own wallet algorithm (<c>EncryptionPipelineService</c> wraps
    /// with <c>recipient.Algorithm</c>). Nothing reads this value yet. Phase 2 (SEC-016 PR 8) adds the
    /// dedicated encryption key and sets this to <c>ML-KEM-768</c>.
    /// </remarks>
    public string? DefaultEncryptionAlgorithm { get; set; }

    /// <summary>
    /// The validated signing default. Throws if the configured value is not a usable signing
    /// algorithm; host startup validation normally catches that first.
    /// </summary>
    /// <returns>The registry descriptor for <see cref="DefaultSigningAlgorithm"/>.</returns>
    public AlgorithmDescriptor ResolveSigningAlgorithm() =>
        AlgorithmRegistry.RequirePurpose(
            AlgorithmRegistry.Resolve(DefaultSigningAlgorithm), AlgorithmPurpose.Sign);

    /// <summary>
    /// The validated encryption default, or <c>null</c> when none is configured (recipient's own
    /// algorithm, today's behaviour).
    /// </summary>
    /// <returns>The registry descriptor, or <c>null</c>.</returns>
    public AlgorithmDescriptor? ResolveEncryptionAlgorithm() =>
        string.IsNullOrWhiteSpace(DefaultEncryptionAlgorithm)
            ? null
            : AlgorithmRegistry.RequirePurpose(
                AlgorithmRegistry.Resolve(DefaultEncryptionAlgorithm), AlgorithmPurpose.KeyEncapsulation);
}
