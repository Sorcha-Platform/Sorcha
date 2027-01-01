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
/// SEC-016 CHARACTERISATION TESTS (T012), updated by PR 1b with before/after columns where a list changed.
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
    /// Columns: probe, AlgorithmMapper.TryParseAlgorithm, SignatureAlgorithmConverter before and after
    /// SEC-016 PR 1b, AlgorithmRegistry.TryResolve, AlgorithmRegistry.TryResolveForSignature (the
    /// rule the Validator's ValidationEngine and TransactionValidator now share, SEC-016 PR 1b).
    /// <para>
    /// The CryptoPolicy.KnownAlgorithms column was dropped in PR 1b, with the member itself: it had
    /// no consumer, and it held symmetric and hash names the registry cannot produce.
    /// </para>
    /// </summary>
    private static readonly (string Probe, bool Mapper, bool ConverterBefore, bool ConverterAfter, bool Registry, bool Signature)[] Table =
    [
        ("ED25519",          true,  true,  true,  true,  true),
        ("ed25519",          true,  true,  true,  true,  true),
        ("NISTP256",         true,  true,  true,  true,  true),
        ("NIST-P256",        true,  false, false, true,  true),
        ("P-256",            true,  false, false, true,  true),
        ("P256",             true,  false, false, true,  true),
        ("ECDSA-P256",       true,  false, false, true,  true),
        ("ES256",            true,  false, false, true,  true),
        ("RSA4096",          true,  true,  true,  true,  true),
        ("RSA-4096",         true,  false, false, true,  true),
        ("RSA",              true,  false, false, true,  true),
        ("ML-DSA-65",        true,  true,  true,  true,  true),
        ("MLDSA65",          true,  false, false, true,  true),
        ("ML_DSA_65",        false, true,  true,  true,  true),
        ("SLH-DSA-128s",     true,  true,  true,  true,  true),
        ("SLHDSA128S",       true,  false, false, true,  true),
        ("SLH_DSA_128s",     false, true,  true,  true,  true),
        ("SLH-DSA-192s",     true,  false, true,  true,  true),
        ("SLHDSA192S",       true,  false, false, true,  true),
        ("SLH_DSA_192s",     false, false, true,  true,  true),
        ("ML-KEM-768",       true,  false, false, true,  false),
        ("MLKEM768",         true,  false, false, true,  false),
        ("ML_KEM_768",       false, false, false, true,  false),
        ("0",                false, true,  false, false, false),  // converter changed
        ("16",               false, true,  false, false, false),  // converter changed
        (" ED25519 ",        false, true,  false, false, false),  // converter changed
        ("BOGUS",            false, false, false, false, false),
        ("ML-DSA_65",        false, true,  false, false, false),  // converter changed
        ("ED25519,NISTP256", false, true,  false, false, false),  // converter changed
    ];

    public static TheoryData<string, bool> MapperRows() => Column(r => r.Mapper);
    public static TheoryData<string, bool> ConverterRows() => Column(r => r.ConverterAfter);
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
        // Pins current behaviour. Unchanged by SEC-016 PR 1b: AlgorithmMapper still has its own list
        // (it rejects underscore spellings), and ValidationEngine's signature rule still uses it.
        AlgorithmMapper.TryParseAlgorithm(probe, out _).Should().Be(acceptedToday);
    }

    [Theory]
    [MemberData(nameof(ConverterRows))]
    public void SignatureAlgorithmConverter_FailsClosedOnRead(string probe, bool accepted)
    {
        // SEC-016 PR 1b: was Characterisation_SignatureAlgorithmConverter_PinsCurrentBehaviour, which
        // pinned the Enum.TryParse reader (the ConverterBefore column).
        var json = JsonSerializer.Serialize(probe);
        var act = () => JsonSerializer.Deserialize<SignatureAlgorithm>(json);

        if (accepted)
        {
            act.Should().NotThrow();
        }
        else
        {
            act.Should().Throw<JsonException>();
        }
    }

    [Theory]
    [InlineData("\"0\"")]
    [InlineData("\"16\"")]
    [InlineData("0")]
    [InlineData("16")]
    [InlineData("true")]
    [InlineData("null")]
    public void SignatureAlgorithmConverter_NumericOrNonStringInput_ThrowsJsonException(string json)
    {
        // SEC-016 PR 1b: was Characterisation_SignatureAlgorithmConverter_NumericStringsBecomeEnumValues_IncludingUndefined,
        // which pinned "0" reading as ED25519 and "16" as an UNDEFINED SignatureAlgorithm value.
        var act = () => JsonSerializer.Deserialize<SignatureAlgorithm>(json);

        act.Should().Throw<JsonException>();
    }

    [Theory]
    [InlineData(SignatureAlgorithm.ED25519, "ED25519")]
    [InlineData(SignatureAlgorithm.NISTP256, "NISTP256")]
    [InlineData(SignatureAlgorithm.RSA4096, "RSA4096")]
    [InlineData(SignatureAlgorithm.ML_DSA_65, "ML_DSA_65")]
    [InlineData(SignatureAlgorithm.SLH_DSA_128s, "SLH_DSA_128s")]
    [InlineData(SignatureAlgorithm.SLH_DSA_192s, "SLH_DSA_192s")]
    public void SignatureAlgorithmConverter_Write_EmitsTheEnumNameUnchanged(SignatureAlgorithm value, string expected)
    {
        // Canonical bytes of sealed payloads must not move: these are exactly the strings the
        // converter wrote before SEC-016 PR 1b.
        JsonSerializer.Serialize(value).Should().Be($"\"{expected}\"");
        JsonSerializer.Deserialize<SignatureAlgorithm>($"\"{expected}\"").Should().Be(value);
    }

    [Fact]
    public void SignatureAlgorithm_OrdinalsAreAppendOnly()
    {
        // Persisted as an ordinal in places; members are appended, never renumbered.
        ((int)SignatureAlgorithm.ED25519).Should().Be(0);
        ((int)SignatureAlgorithm.NISTP256).Should().Be(1);
        ((int)SignatureAlgorithm.RSA4096).Should().Be(2);
        ((int)SignatureAlgorithm.ML_DSA_65).Should().Be(3);
        ((int)SignatureAlgorithm.SLH_DSA_128s).Should().Be(4);
        ((int)SignatureAlgorithm.SLH_DSA_192s).Should().Be(5);
        Enum.GetValues<SignatureAlgorithm>().Should().HaveCount(6);
    }

    [Fact]
    public void SignatureAlgorithmConverter_EveryAcceptedSpelling_ResolvesInRegistryToTheMatchingNetwork()
    {
        // The join Register.Models cannot check itself (it does not reference Sorcha.Cryptography):
        // every spelling the converter reads must name the same algorithm in the registry, and that
        // algorithm must be an enabled signing algorithm.
        var accepted = Table.Where(r => r.ConverterAfter).Select(r => r.Probe).ToList();
        accepted.Should().NotBeEmpty();

        foreach (var probe in accepted)
        {
            var member = JsonSerializer.Deserialize<SignatureAlgorithm>(JsonSerializer.Serialize(probe));

            AlgorithmRegistry.TryResolveForSignature(probe, out var descriptor).Should().BeTrue(probe);
            descriptor!.Network.ToString().Should().Be(member.ToString(), probe);
        }

        foreach (var member in Enum.GetValues<SignatureAlgorithm>())
        {
            AlgorithmRegistry.TryResolveForSignature(member.ToString(), out var descriptor).Should().BeTrue();
            descriptor!.Network.ToString().Should().Be(member.ToString());
        }
    }

    [Fact]
    public void SignatureAlgorithmConverter_ReadsEveryCanonicalSigningName()
    {
        // SEC-016 PR 10c: the wallet's sign response reports the CANONICAL name ("ML-DSA-65"), and the
        // register-creation wizard now forwards exactly that as SignedAttestation.Algorithm (it used to
        // send the wallet model's spelling). Every canonical signing name must bind on the server.
        foreach (var name in AlgorithmRegistry.SignatureAlgorithmNames)
        {
            var member = JsonSerializer.Deserialize<SignatureAlgorithm>(JsonSerializer.Serialize(name));
            member.ToString().Should().Be(AlgorithmRegistry.Resolve(name).Network.ToString(), name);
        }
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
        Func<(string Probe, bool Mapper, bool ConverterBefore, bool ConverterAfter, bool Registry, bool Signature), bool> select)
    {
        var data = new TheoryData<string, bool>();
        foreach (var row in Table)
        {
            data.Add(row.Probe, select(row));
        }

        return data;
    }
}
