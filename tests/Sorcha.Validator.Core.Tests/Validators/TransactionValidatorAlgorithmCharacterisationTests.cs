// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Moq;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Validator.Core.Validators;
using Xunit;

namespace Sorcha.Validator.Core.Tests.Validators;

/// <summary>
/// SEC-016 T012 CHARACTERISATION TESTS. These pin current behaviour; SEC-016 PR 1b changes this.
/// <para>
/// Calls the real <see cref="TransactionValidator.ValidateSignatures"/> with each probe and pins
/// whether <c>TX_017</c> (unsupported algorithm) is raised. Notably it rejects the canonical
/// <c>NISTP256</c> and <c>RSA4096</c> that <c>AlgorithmMapper</c> emits.
/// </para>
/// </summary>
public class TransactionValidatorAlgorithmCharacterisationTests
{
    // Same probe rows as AlgorithmListCharacterisationTests (Sorcha.Cryptography.Tests).
    private static readonly (string Probe, bool AcceptedToday)[] Table =
    [
        ("ED25519",       true),
        ("ed25519",       true),
        ("NISTP256",      false),
        ("NIST-P256",     true),
        ("P-256",         false),
        ("P256",          false),
        ("ECDSA-P256",    false),
        ("ES256",         false),
        ("RSA4096",       false),
        ("RSA-4096",      true),
        ("RSA",           false),
        ("ML-DSA-65",     true),
        ("MLDSA65",       false),
        ("ML_DSA_65",     false),
        ("SLH-DSA-128s",  true),
        ("SLHDSA128S",    false),
        ("SLH_DSA_128s",  false),
        ("SLH-DSA-192s",  true),
        ("SLHDSA192S",    false),
        ("SLH_DSA_192s",  false),
        ("ML-KEM-768",    false),
        ("MLKEM768",      false),
        ("ML_KEM_768",    false),
        ("0",             false),
        ("16",            false),
        (" ED25519 ",     false),
        ("BOGUS",         false),
    ];

    public static TheoryData<string, bool> Rows()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (probe, accepted) in Table)
        {
            data.Add(probe, accepted);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void Characterisation_TransactionValidatorValidAlgorithms_PinsCurrentBehaviour(string probe, bool acceptedToday)
    {
        // Pins current behaviour; SEC-016 PR 1b changes this.
        var validator = new TransactionValidator(new Mock<IHashProvider>().Object);

        var result = validator.ValidateSignatures([new TransactionSignature("key", "sig", probe)], "tx-1");

        result.Errors.Any(e => e.Code == "TX_017").Should().Be(!acceptedToday);
    }
}
