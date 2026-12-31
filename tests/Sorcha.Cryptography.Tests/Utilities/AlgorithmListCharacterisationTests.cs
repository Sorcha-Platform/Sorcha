// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Genesis;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 T012 CHARACTERISATION TESTS. These pin current behaviour; SEC-016 PR 1b changes this.
/// <para>
/// Each existing algorithm-name list is called for real (not copied) with the full probe set, and its
/// accept/reject outcome is pinned literally. They are deliberately not "correct" — several lists
/// reject spellings the others accept. When PR 1b routes a list through <see cref="AlgorithmRegistry"/>,
/// the expected column for that list changes, and the diff is the review artefact.
/// </para>
/// The Validator lists live in their own test projects:
/// <c>ValidationEngineCryptoPolicyCharacterisationTests</c> and
/// <c>TransactionValidatorAlgorithmCharacterisationTests</c>.
/// </summary>
public class AlgorithmListCharacterisationTests
{
    /// <summary>
    /// The probe set: every registry name and alias, plus hazard inputs. Row order is the PR table.
    /// Columns: probe, AlgorithmMapper.TryParseAlgorithm, SignatureAlgorithmConverter,
    /// AlgorithmRegistry.TryResolve, AlgorithmRegistry.TryResolveForSignature (the rule the Validator's
    /// ValidationEngine and TransactionValidator now share, SEC-016 PR 1b).
    /// <para>
    /// The CryptoPolicy.KnownAlgorithms column was dropped in PR 1b, with the member itself: it had
    /// no consumer, and it held symmetric and hash names the registry cannot produce.
    /// </para>
    /// </summary>
    private static readonly (string Probe, bool Mapper, bool Converter, bool Registry, bool Signature)[] Table =
    [
        ("ED25519",      true,  true,  true,  true),
        ("ed25519",      true,  true,  true,  true),
        ("NISTP256",     true,  true,  true,  true),
        ("NIST-P256",    true,  false, true,  true),
        ("P-256",        true,  false, true,  true),
        ("P256",         true,  false, true,  true),
        ("ECDSA-P256",   true,  false, true,  true),
        ("ES256",        true,  false, true,  true),
        ("RSA4096",      true,  true,  true,  true),
        ("RSA-4096",     true,  false, true,  true),
        ("RSA",          true,  false, true,  true),
        ("ML-DSA-65",    true,  true,  true,  true),
        ("MLDSA65",      true,  false, true,  true),
        ("ML_DSA_65",    false, true,  true,  true),
        ("SLH-DSA-128s", true,  true,  true,  true),
        ("SLHDSA128S",   true,  false, true,  true),
        ("SLH_DSA_128s", false, true,  true,  true),
        ("SLH-DSA-192s", true,  false, true,  true),
        ("SLHDSA192S",   true,  false, true,  true),
        ("SLH_DSA_192s", false, false, true,  true),
        ("ML-KEM-768",   true,  false, true,  false),
        ("MLKEM768",     true,  false, true,  false),
        ("ML_KEM_768",   false, false, true,  false),
        ("0",            false, true,  false, false),
        ("16",           false, true,  false, false),
        (" ED25519 ",    false, true,  false, false),
        ("BOGUS",        false, false, false, false),
    ];

    public static TheoryData<string, bool> MapperRows() => Column(r => r.Mapper);
    public static TheoryData<string, bool> ConverterRows() => Column(r => r.Converter);
    public static TheoryData<string, bool> RegistryRows() => Column(r => r.Registry);
    public static TheoryData<string, bool> SignatureRows() => Column(r => r.Signature);

    [Fact]
    public void Table_CoversEveryRegistryNameAndAlias()
    {
        var probes = Table.Select(r => r.Probe).ToHashSet(StringComparer.Ordinal);

        foreach (var descriptor in AlgorithmRegistry.All)
        {
            probes.Should().Contain(descriptor.CanonicalName);
            foreach (var alias in descriptor.Aliases)
            {
                probes.Should().Contain(alias);
            }
        }
    }

    [Theory]
    [MemberData(nameof(MapperRows))]
    public void Characterisation_AlgorithmMapperTryParseAlgorithm_PinsCurrentBehaviour(string probe, bool acceptedToday)
    {
        // Pins current behaviour; SEC-016 PR 1b changes this.
        AlgorithmMapper.TryParseAlgorithm(probe, out _).Should().Be(acceptedToday);
    }

    [Theory]
    [MemberData(nameof(ConverterRows))]
    public void Characterisation_SignatureAlgorithmConverter_PinsCurrentBehaviour(string probe, bool acceptedToday)
    {
        // Pins current behaviour; SEC-016 PR 1b changes this.
        var json = JsonSerializer.Serialize(probe);
        var act = () => JsonSerializer.Deserialize<SignatureAlgorithm>(json);

        if (acceptedToday)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<JsonException>();
        }
    }

    [Fact]
    public void Characterisation_SignatureAlgorithmConverter_NumericStringsBecomeEnumValues_IncludingUndefined()
    {
        // Pins current behaviour; SEC-016 PR 1b changes this. Enum.TryParse accepts numeric strings,
        // so "0" silently reads as ED25519 and "16" reads as an UNDEFINED SignatureAlgorithm value.
        JsonSerializer.Deserialize<SignatureAlgorithm>("\"0\"").Should().Be(SignatureAlgorithm.ED25519);

        var sixteen = JsonSerializer.Deserialize<SignatureAlgorithm>("\"16\"");
        ((int)sixteen).Should().Be(16);
        Enum.IsDefined(sixteen).Should().BeFalse();
    }

    [Theory]
    [MemberData(nameof(RegistryRows))]
    public void Registry_AcceptsEveryLegacySpelling_AndRejectsHazards(string probe, bool accepted)
    {
        AlgorithmRegistry.TryResolve(probe, out _).Should().Be(accepted);
    }

    [Theory]
    [MemberData(nameof(SignatureRows))]
    public void Registry_TryResolveForSignature_AcceptsSigningAlgorithmsOnly(string probe, bool accepted)
    {
        AlgorithmRegistry.TryResolveForSignature(probe, out var descriptor).Should().Be(accepted);
        if (accepted)
        {
            descriptor!.Purpose.HasFlag(AlgorithmPurpose.Sign).Should().BeTrue();
        }
        else
        {
            descriptor.Should().BeNull();
        }
    }

    [Fact]
    public void Registry_SignatureAlgorithmNames_AreTheEnabledSigningCanonicalNames()
    {
        AlgorithmRegistry.SignatureAlgorithmNames.Should().Equal(
            "ED25519", "NISTP256", "RSA4096", "ML-DSA-65", "SLH-DSA-128s", "SLH-DSA-192s");
    }

    [Fact]
    public void EmbeddedGenesis_EverySignatureAlgorithmString_ResolvesInTheRegistry()
    {
        var genesis = GenesisFileLoader.Load(null);

        genesis.Should().NotBeNull("the embedded genesis must be a real file, not a placeholder");
        var algorithms = new List<string> { genesis!.GenesisTransaction.Signature.Algorithm };
        // Roster entries deserialise into SignatureAlgorithm; SignatureAlgorithmConverter writes ToString().
        algorithms.AddRange(genesis.ValidatorRoster.Validators.Select(v => v.Algorithm.ToString()));

        algorithms.Should().NotBeEmpty();
        foreach (var algorithm in algorithms)
        {
            AlgorithmRegistry.TryResolve(algorithm, out var descriptor).Should().BeTrue(algorithm);
            AlgorithmRegistry.RequirePurpose(descriptor!, AlgorithmPurpose.Sign);
        }
    }

    private static TheoryData<string, bool> Column(
        Func<(string Probe, bool Mapper, bool Converter, bool Registry, bool Signature), bool> select)
    {
        var data = new TheoryData<string, bool>();
        foreach (var row in Table)
        {
            data.Add(row.Probe, select(row));
        }

        return data;
    }
}
