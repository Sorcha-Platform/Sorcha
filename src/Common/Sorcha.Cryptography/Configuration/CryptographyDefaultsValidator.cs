// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Options;
using Sorcha.Cryptography.Utilities;

namespace Sorcha.Cryptography.Configuration;

/// <summary>
/// Validates <see cref="CryptographyDefaultsOptions"/> against <see cref="AlgorithmRegistry"/>.
/// Registered with <c>ValidateOnStart</c>, so a bad default fails host startup rather than the first
/// key creation.
/// </summary>
public sealed class CryptographyDefaultsValidator : IValidateOptions<CryptographyDefaultsOptions>
{
    /// <inheritdoc />
    public ValidateOptionsResult Validate(string? name, CryptographyDefaultsOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);

        var failures = new List<string>();

        Check(
            failures,
            $"{CryptographyDefaultsOptions.SectionName}:{nameof(CryptographyDefaultsOptions.DefaultSigningAlgorithm)}",
            options.DefaultSigningAlgorithm,
            AlgorithmPurpose.Sign);

        // Unset is valid: today's behaviour (wrap to the recipient's own algorithm). A JSON null and an
        // empty environment variable both arrive as an empty string, so empty means unset too.
        if (!string.IsNullOrWhiteSpace(options.DefaultEncryptionAlgorithm))
        {
            Check(
                failures,
                $"{CryptographyDefaultsOptions.SectionName}:{nameof(CryptographyDefaultsOptions.DefaultEncryptionAlgorithm)}",
                options.DefaultEncryptionAlgorithm,
                AlgorithmPurpose.KeyEncapsulation);
        }

        return failures.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(failures);
    }

    private static void Check(List<string> failures, string key, string? value, AlgorithmPurpose purpose)
    {
        if (!AlgorithmRegistry.TryResolve(value, out var descriptor))
        {
            failures.Add($"{key} = '{value}' is not a known algorithm.");
            return;
        }

        if ((descriptor.Purpose & purpose) != purpose)
        {
            failures.Add(
                $"{key} = '{value}' ({descriptor.CanonicalName}) cannot be used for {purpose}; it supports {descriptor.Purpose}.");
        }

        // A default is for NEW keys, so only an algorithm that new keys may use qualifies (design §2).
        if (descriptor.Status is not (AlgorithmStatus.Preferred or AlgorithmStatus.Acceptable))
        {
            failures.Add(
                $"{key} = '{value}' ({descriptor.CanonicalName}) has status {descriptor.Status}; a default must be Preferred or Acceptable.");
        }
    }
}
