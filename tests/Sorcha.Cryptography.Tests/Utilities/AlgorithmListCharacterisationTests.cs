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
    /// Columns: probe, AlgorithmMapper.TryParseAlgorithm, CryptoPolicy.KnownAlgorithms.All,
    /// SignatureAlgorithmConverter, AlgorithmRegistry.
    /// </summary>
    private static readonly (string Probe, bool Mapper, bool KnownAlgorithms, bool Converter, bool Registry)[] Table =
    [
        ("ED25519",       true,  true,  true,  true),
        ("ed25519",       true,  true,  true,  true),
        ("NISTP256",      true,  true,  true,  true),
        ("NIST-P256",     true,  false, false, true),
        ("P-256",         true,  false, false, true),
        ("P256",          true,  false, false, true),
        ("ECDSA-P256",    true,  false, false, true),
        ("ES256",         true,  false, false, true),
        ("RSA4096",       true,  true,  true,  true),
        ("RSA-4096",      true,  false, false, true),
        ("RSA",           true,  false, false, true),
        ("ML-DSA-65",     true,  true,  true,  true),
        ("MLDSA65",       true,  false, false, true),
        ("ML_DSA_65",     false, false, true,  true),
        ("SLH-DSA-128s",  true,  true,  true,  true),
        ("SLHDSA128S",    true,  false, false, true),
        ("SLH_DSA_128s",  false, false, true,  true),
        ("SLH-DSA-192s",  true,  false, false, true),
        ("SLHDSA192S",    true,  false, false, true),
        ("SLH_DSA_192s",  false, false, false, true),
        ("ML-KEM-768",    true,  true,  false, true),
        ("MLKEM768",      true,  false, false, true),
        ("ML_KEM_768",    false, false, false, true),
        ("0",             false, false, true,  false),
        ("16",            false, false, true,  false),
        (" ED25519 ",     false, false, true,  false),
        ("BOGUS",         false, false, false, false),
    ];

    public static TheoryData<string, bool> MapperRows() => Column(r => r.Mapper);
    public static TheoryData<string, bool> KnownAlgorithmsRows() => Column(r => r.KnownAlgorithms);
    public static TheoryData<string, bool> ConverterRows() => Column(r => r.Converter);
    public static TheoryData<string, bool> RegistryRows() => Column(r => r.Registry);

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
    [MemberData(nameof(KnownAlgorithmsRows))]
    public void Characterisation_CryptoPolicyKnownAlgorithms_PinsCurrentBehaviour(string probe, bool acceptedToday)
    {
        // Pins current behaviour; SEC-016 PR 1b changes this. KnownAlgorithms has no matching
        // method and no consumer in src/; membership is characterised case-insensitively, the way
        // CryptoPolicy.IsValid compares its own algorithm lists.
        CryptoPolicy.KnownAlgorithms.All.Contains(probe, StringComparer.OrdinalIgnoreCase)
            .Should().Be(acceptedToday);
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
        Func<(string Probe, bool Mapper, bool KnownAlgorithms, bool Converter, bool Registry), bool> select)
    {
        var data = new TheoryData<string, bool>();
        foreach (var row in Table)
        {
            data.Add(row.Probe, select(row));
        }

        return data;
    }
}
