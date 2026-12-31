// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;

namespace Sorcha.Cli.Infrastructure;

/// <summary>
/// Labels a signature the Wallet Service returned with the algorithm it reports (SEC-016). Shared by
/// every CLI command that records a wallet signature on the ledger, so none of them can fall back
/// to ED25519, which mislabelled any other key.
/// </summary>
internal static class SignatureAlgorithmLabel
{
    /// <summary>
    /// Resolves the reported algorithm through the registry.
    /// </summary>
    /// <param name="reported">The <c>algorithm</c> field of the sign response.</param>
    /// <param name="what">What was signed, for the error message (for example "the register attestation").</param>
    /// <param name="algorithm">The resolved algorithm when this returns <c>true</c>.</param>
    /// <param name="error">An operator-facing message when this returns <c>false</c>.</param>
    /// <returns><c>true</c> when the reported algorithm is a known signing algorithm.</returns>
    public static bool TryResolve(string? reported, string what, out SignatureAlgorithm algorithm, out string? error)
    {
        try
        {
            algorithm = SignatureAlgorithmNames.ToSignatureEnum<SignatureAlgorithm>(reported);
            error = null;
            return true;
        }
        catch (Exception ex) when (ex is UnknownAlgorithmException
            or AlgorithmPurposeMismatchException or NotSupportedException)
        {
            algorithm = default;
            error = $"The wallet service did not return a usable signing algorithm for {what} ({ex.Message}). "
                + "It is never assumed; upgrade the wallet service.";
            return false;
        }
    }
}
