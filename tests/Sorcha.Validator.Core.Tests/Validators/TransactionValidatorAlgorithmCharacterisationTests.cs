// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Moq;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Validator.Core.Validators;
using Xunit;

namespace Sorcha.Validator.Core.Tests.Validators;

/// <summary>
/// SEC-016 characterisation of <see cref="TransactionValidator.ValidateSignatures"/>'s algorithm check
/// (<c>TX_017</c>), before and after PR 1b.
/// <para>
/// T012 pinned the old private list, which rejected the canonical <c>NISTP256</c> and <c>RSA4096</c>
/// that <c>AlgorithmMapper</c> emits. PR 1b routes the check through
/// <c>AlgorithmRegistry.TryResolveForSignature</c>, so the <c>AcceptedAfter</c> column is the
/// registry's signing set. <c>AcceptedBefore</c> is kept as the record of what changed, and
/// <see cref="NoSpellingAcceptedBefore_IsRefusedAfter"/> proves the change only widens.
/// </para>
/// TX_017 is reached only from <c>POST /api/v1/transactions/validate</c> (mempool admission). The
/// consensus fallback in <c>ConsensusEngine</c> calls <c>ValidateTransactionStructure</c>, which
/// checks only that an algorithm is present (<c>TX_009</c>).
/// </summary>
public class TransactionValidatorAlgorithmCharacterisationTests
{
    // Same probe rows as AlgorithmListCharacterisationTests (Sorcha.Cryptography.Tests), including
    // the two hazard rows the old Enum.TryParse-based converter accepted (mixed separators, comma lists).
    private static readonly (string Probe, bool AcceptedBefore, bool AcceptedAfter)[] Table =
    [
        ("ED25519",          true,  true),
        ("ed25519",          true,  true),
        ("NISTP256",         false, true),   // canonical name AlgorithmMapper emits
        ("NIST-P256",        true,  true),
        ("P-256",            false, true),   // registry alias (participant schema v1 spelling)
        ("P256",             false, true),
        ("ECDSA-P256",       false, true),
        ("ES256",            false, true),   // JOSE name; registry alias
        ("RSA4096",          false, true),   // canonical name AlgorithmMapper emits
        ("RSA-4096",         true,  true),
        ("RSA",              false, true),
        ("ML-DSA-65",        true,  true),
        ("MLDSA65",          false, true),
        ("ML_DSA_65",        false, true),   // enum-name spelling (SignatureAlgorithm.ToString())
        ("SLH-DSA-128s",     true,  true),
        ("SLHDSA128S",       false, true),
        ("SLH_DSA_128s",     false, true),
        ("SLH-DSA-192s",     true,  true),
        ("SLHDSA192S",       false, true),
        ("SLH_DSA_192s",     false, true),
        ("ML-KEM-768",       false, false),  // key encapsulation only: cannot have signed
        ("MLKEM768",         false, false),
        ("ML_KEM_768",       false, false),
        ("0",                false, false),
        ("16",               false, false),
        (" ED25519 ",        false, false),
        ("BOGUS",            false, false),
        ("ML-DSA_65",        false, false),
        ("ED25519,NISTP256", false, false),
    ];

    public static TheoryData<string, bool> Rows()
    {
        var data = new TheoryData<string, bool>();
        foreach (var (probe, _, after) in Table)
        {
            data.Add(probe, after);
        }

        return data;
    }

    [Theory]
    [MemberData(nameof(Rows))]
    public void TransactionValidatorAlgorithmCheck_ResolvesThroughRegistry(string probe, bool accepted)
    {
        // SEC-016 PR 1b: was Characterisation_TransactionValidatorValidAlgorithms_PinsCurrentBehaviour,
        // which pinned the pre-registry private list (the AcceptedBefore column).
        var validator = new TransactionValidator(new Mock<IHashProvider>().Object);

        var result = validator.ValidateSignatures([new TransactionSignature("key", "sig", probe)], "tx-1");

        result.Errors.Any(e => e.Code == "TX_017").Should().Be(!accepted);
    }

    [Fact]
    public void NoSpellingAcceptedBefore_IsRefusedAfter()
    {
        // Replay safety: a transaction admitted before PR 1b must still be admitted after it. The
        // AcceptedBefore column is T012's executed pin of the old list, kept verbatim; this guards
        // the table against an edit that would quietly narrow acceptance.
        Table.Where(r => r.AcceptedBefore && !r.AcceptedAfter).Select(r => r.Probe)
            .Should().BeEmpty();
    }

    [Fact]
    public void TransactionValidatorAlgorithmCheck_RefusalMessageNamesTheAcceptedCanonicalNames()
    {
        var validator = new TransactionValidator(new Mock<IHashProvider>().Object);

        var result = validator.ValidateSignatures([new TransactionSignature("key", "sig", "ML-KEM-768")], "tx-1");

        var message = result.Errors.Single(e => e.Code == "TX_017").Message;
        var accepted = message[(message.IndexOf("Must be one of: ", StringComparison.Ordinal) + 16)..];
        accepted.Should().Be("ED25519, NISTP256, RSA4096, ML-DSA-65, SLH-DSA-128s, SLH-DSA-192s");
    }
}
