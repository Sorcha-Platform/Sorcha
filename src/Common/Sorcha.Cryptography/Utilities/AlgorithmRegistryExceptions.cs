// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Enums;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// Thrown by <see cref="AlgorithmRegistry"/> when an algorithm name or <see cref="WalletNetworks"/>
/// value is missing, blank or not recognised. The registry never substitutes a default.
/// </summary>
public sealed class UnknownAlgorithmException : Exception
{
    /// <summary>Creates the exception for an unrecognised algorithm name.</summary>
    /// <param name="algorithmName">The name that was supplied (may be null).</param>
    public UnknownAlgorithmException(string? algorithmName)
        : base(algorithmName is null
            ? "No algorithm was specified."
            : $"Unknown algorithm '{algorithmName}'.")
    {
        AlgorithmName = algorithmName;
    }

    /// <summary>Creates the exception for an undefined <see cref="WalletNetworks"/> value.</summary>
    /// <param name="network">The undefined value.</param>
    public UnknownAlgorithmException(WalletNetworks network)
        : base($"Unknown algorithm network value 0x{(byte)network:X2}.")
    {
        Network = network;
    }

    /// <summary>The name that failed to resolve, when resolving by name.</summary>
    public string? AlgorithmName { get; }

    /// <summary>The network value that failed to resolve, when resolving by value.</summary>
    public WalletNetworks? Network { get; }
}

/// <summary>
/// Thrown by <see cref="AlgorithmRegistry.RequirePurpose"/> when an algorithm is used for something
/// it cannot do, for example ML-KEM-768 used to sign or ML-DSA-65 used to wrap a key.
/// </summary>
public sealed class AlgorithmPurposeMismatchException : Exception
{
    /// <summary>Creates the exception.</summary>
    /// <param name="algorithm">The algorithm's descriptor.</param>
    /// <param name="requiredPurpose">The purpose that was required.</param>
    public AlgorithmPurposeMismatchException(AlgorithmDescriptor algorithm, AlgorithmPurpose requiredPurpose)
        : base($"Algorithm '{algorithm.CanonicalName}' cannot be used for {requiredPurpose}; it supports {algorithm.Purpose}.")
    {
        Algorithm = algorithm;
        RequiredPurpose = requiredPurpose;
    }

    /// <summary>The algorithm that was used.</summary>
    public AlgorithmDescriptor Algorithm { get; }

    /// <summary>The purpose that was required.</summary>
    public AlgorithmPurpose RequiredPurpose { get; }
}
