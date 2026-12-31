// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Enums;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// Maps an algorithm name, as the Wallet Service returns it, onto a ledger signature-algorithm enum
/// such as <c>Sorcha.Register.Models.SignatureAlgorithm</c>. Fails closed (SEC-016 F6).
/// </summary>
/// <remarks>
/// <para>
/// This replaces <c>Enum.TryParse(name, out var a) ? a : ED25519</c>. That pattern labelled any name
/// it could not parse as Ed25519, and the canonical registry names are hyphenated
/// (<c>"ML-DSA-65"</c>), so an ML-DSA-65 signer was silently recorded as Ed25519.
/// </para>
/// <para>
/// The name is resolved through <see cref="AlgorithmRegistry"/>, checked for the
/// <see cref="AlgorithmPurpose.Sign"/> purpose, and the target member is found by the exact,
/// case-sensitive name of its <see cref="WalletNetworks"/> value. The ledger enums share those member
/// names, and the value written for a given member is unchanged (an Ed25519 signer is still written
/// as <c>"ED25519"</c>).
/// </para>
/// <para>
/// Generic so that it can live here, below the ledger models: <c>Sorcha.Register.Models</c> has no
/// dependency on this assembly and must not gain one.
/// </para>
/// </remarks>
public static class SignatureAlgorithmNames
{
    /// <summary>
    /// Resolves <paramref name="algorithmName"/> to the <typeparamref name="TEnum"/> member for the
    /// same signing algorithm.
    /// </summary>
    /// <typeparam name="TEnum">The ledger enum, for example <c>SignatureAlgorithm</c>.</typeparam>
    /// <param name="algorithmName">A registry name or alias, for example <c>"ML-DSA-65"</c>.</param>
    /// <returns>The matching enum member.</returns>
    /// <exception cref="UnknownAlgorithmException">The name is absent, blank or unknown.</exception>
    /// <exception cref="AlgorithmPurposeMismatchException">The algorithm cannot sign.</exception>
    /// <exception cref="NotSupportedException"><typeparamref name="TEnum"/> has no member for the algorithm.</exception>
    public static TEnum ToSignatureEnum<TEnum>(string? algorithmName)
        where TEnum : struct, Enum
    {
        if (!AlgorithmRegistry.TryResolve(algorithmName, out var descriptor))
        {
            throw new UnknownAlgorithmException(algorithmName);
        }

        AlgorithmRegistry.RequirePurpose(descriptor, AlgorithmPurpose.Sign);

        var memberName = descriptor.Network.ToString();
        if (Enum.TryParse<TEnum>(memberName, ignoreCase: false, out var value)
            && Enum.IsDefined(value)
            && string.Equals(value.ToString(), memberName, StringComparison.Ordinal))
        {
            return value;
        }

        throw new NotSupportedException(
            $"Signing algorithm '{descriptor.CanonicalName}' has no {typeof(TEnum).Name} value, so it cannot be recorded.");
    }
}
