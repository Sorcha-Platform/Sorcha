// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Diagnostics.CodeAnalysis;
using Sorcha.Cryptography.Enums;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// The single source of algorithm names, aliases, purpose, status and sizes (SEC-016 design §2).
/// </summary>
/// <remarks>
/// <para>
/// Fails closed. <see cref="Resolve(string)"/> returns a descriptor or throws
/// <see cref="UnknownAlgorithmException"/>; there is no default and no out-param default. Numeric
/// strings such as <c>"0"</c> are never accepted, and nor is padded input such as
/// <c>" ED25519 "</c>. Matching is otherwise case-insensitive.
/// </para>
/// <para>
/// Canonical names come from <see cref="AlgorithmMapper.ToAlgorithmName"/>, so the two cannot drift.
/// This type is an addition only: no existing caller routes through it yet (SEC-016 PR 1b does that).
/// </para>
/// </remarks>
public static class AlgorithmRegistry
{
    private static readonly AlgorithmDescriptor[] Descriptors =
    [
        Describe(WalletNetworks.ED25519,
            aliases: [],
            AlgorithmPurpose.Sign | AlgorithmPurpose.KeyEncapsulation,
            publicKey: 32, signatureOrCiphertext: 64, storedPrivateKey: 64, wrappedKey: 80,
            recoverable: true),

        Describe(WalletNetworks.NISTP256,
            aliases: ["NIST-P256", "P-256", "P256", "ECDSA-P256", "ES256"],
            AlgorithmPurpose.Sign | AlgorithmPurpose.KeyEncapsulation,
            publicKey: 64, signatureOrCiphertext: 64, storedPrivateKey: 32, wrappedKey: 124,
            recoverable: true),

        // RSA-4096 remains Acceptable for verification, but it is not phrase-recoverable: a seeded
        // key-generation request is refused (#1689).
        Describe(WalletNetworks.RSA4096,
            aliases: ["RSA-4096", "RSA"],
            AlgorithmPurpose.Sign | AlgorithmPurpose.KeyEncapsulation,
            publicKey: 526, signatureOrCiphertext: 512, storedPrivateKey: 2348, wrappedKey: 512,
            recoverable: false, privateKeyIsNominal: true),

        Describe(WalletNetworks.ML_DSA_65,
            aliases: ["MLDSA65", "ML_DSA_65"],
            AlgorithmPurpose.Sign,
            publicKey: 1952, signatureOrCiphertext: 3309, storedPrivateKey: 4032, wrappedKey: null,
            recoverable: true),

        Describe(WalletNetworks.SLH_DSA_128s,
            aliases: ["SLHDSA128S", "SLH_DSA_128s"],
            AlgorithmPurpose.Sign,
            publicKey: 32, signatureOrCiphertext: 7856, storedPrivateKey: 64, wrappedKey: null,
            recoverable: true),

        Describe(WalletNetworks.ML_KEM_768,
            aliases: ["MLKEM768", "ML_KEM_768"],
            AlgorithmPurpose.KeyEncapsulation,
            publicKey: 1184, signatureOrCiphertext: 1088, storedPrivateKey: 2400, wrappedKey: 1160,
            recoverable: true),

        Describe(WalletNetworks.SLH_DSA_192s,
            aliases: ["SLHDSA192S", "SLH_DSA_192s"],
            AlgorithmPurpose.Sign,
            publicKey: 48, signatureOrCiphertext: 16224, storedPrivateKey: 96, wrappedKey: null,
            recoverable: true),
    ];

    private static readonly Dictionary<string, AlgorithmDescriptor> ByName = BuildNameIndex();

    private static readonly Dictionary<WalletNetworks, AlgorithmDescriptor> ByNetwork =
        Descriptors.ToDictionary(d => d.Network);

    /// <summary>Every registered algorithm, in <see cref="WalletNetworks"/> declaration order.</summary>
    public static IReadOnlyList<AlgorithmDescriptor> All { get; } = Array.AsReadOnly(Descriptors);

    /// <summary>
    /// Resolves an algorithm name (canonical or alias, case-insensitive) to its descriptor.
    /// </summary>
    /// <param name="name">The algorithm name.</param>
    /// <returns>The matching descriptor.</returns>
    /// <exception cref="UnknownAlgorithmException">
    /// The name is null, empty, whitespace, padded, numeric or not recognised.
    /// </exception>
    public static AlgorithmDescriptor Resolve(string name) =>
        TryResolve(name, out var descriptor) ? descriptor : throw new UnknownAlgorithmException(name);

    /// <summary>
    /// Attempts to resolve an algorithm name (canonical or alias, case-insensitive).
    /// </summary>
    /// <param name="name">The algorithm name.</param>
    /// <param name="descriptor">The matching descriptor, or <c>null</c> on failure. Never a default.</param>
    /// <returns><c>true</c> when the name resolved.</returns>
    public static bool TryResolve(string? name, [NotNullWhen(true)] out AlgorithmDescriptor? descriptor)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            descriptor = null;
            return false;
        }

        return ByName.TryGetValue(name, out descriptor);
    }

    /// <summary>Resolves a <see cref="WalletNetworks"/> value to its descriptor.</summary>
    /// <param name="network">The network value.</param>
    /// <returns>The matching descriptor.</returns>
    /// <exception cref="UnknownAlgorithmException">The value is not a defined, registered member.</exception>
    public static AlgorithmDescriptor Resolve(WalletNetworks network) =>
        Enum.IsDefined(network) && ByNetwork.TryGetValue(network, out var descriptor)
            ? descriptor
            : throw new UnknownAlgorithmException(network);

    /// <summary>
    /// Asserts that an algorithm supports a purpose.
    /// </summary>
    /// <param name="descriptor">The algorithm.</param>
    /// <param name="purpose">The required purpose; must not be <see cref="AlgorithmPurpose.None"/>.</param>
    /// <returns>The same descriptor, for chaining.</returns>
    /// <exception cref="AlgorithmPurposeMismatchException">The algorithm does not support the purpose.</exception>
    /// <exception cref="ArgumentException"><paramref name="purpose"/> is <see cref="AlgorithmPurpose.None"/>.</exception>
    public static AlgorithmDescriptor RequirePurpose(AlgorithmDescriptor descriptor, AlgorithmPurpose purpose)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        if (purpose == AlgorithmPurpose.None)
        {
            throw new ArgumentException("A purpose must be specified.", nameof(purpose));
        }

        return (descriptor.Purpose & purpose) == purpose
            ? descriptor
            : throw new AlgorithmPurposeMismatchException(descriptor, purpose);
    }

    private static AlgorithmDescriptor Describe(
        WalletNetworks network,
        string[] aliases,
        AlgorithmPurpose purpose,
        int publicKey,
        int signatureOrCiphertext,
        int storedPrivateKey,
        int? wrappedKey,
        bool recoverable,
        bool privateKeyIsNominal = false) => new()
    {
        Network = network,
        CanonicalName = AlgorithmMapper.ToAlgorithmName(network),
        Aliases = Array.AsReadOnly(aliases),
        Purpose = purpose,
        Status = AlgorithmStatus.Acceptable,
        PublicKeyBytes = publicKey,
        SignatureOrCiphertextBytes = signatureOrCiphertext,
        StoredPrivateKeyBytes = storedPrivateKey,
        StoredPrivateKeyBytesIsNominal = privateKeyIsNominal,
        WrappedKeyBytes = wrappedKey,
        RecoverableFromPhrase = recoverable,
    };

    private static Dictionary<string, AlgorithmDescriptor> BuildNameIndex()
    {
        var index = new Dictionary<string, AlgorithmDescriptor>(StringComparer.OrdinalIgnoreCase);
        foreach (var descriptor in Descriptors)
        {
            foreach (var name in descriptor.Aliases.Prepend(descriptor.CanonicalName))
            {
                // Add, not indexer: a name claimed by two algorithms is a registry bug, and must
                // fail loudly at type initialisation rather than let the later entry win.
                index.Add(name, descriptor);
            }
        }

        return index;
    }
}
