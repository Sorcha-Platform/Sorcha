// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;

namespace Sorcha.Cryptography.Tests.Unit.Pqc.Acvp;

/// <summary>
/// One NIST ACVP test case: the group it belongs to, its prompt fields and its expected-result fields.
/// Field values are left as <see cref="JsonElement"/> so nothing is reinterpreted on the way in.
/// </summary>
public sealed record AcvpCase(int TgId, int TcId, JsonElement Group, JsonElement Prompt, JsonElement Expected)
{
    /// <summary>A hex prompt field, decoded.</summary>
    public byte[] PromptHex(string name) => Convert.FromHexString(Prompt.GetProperty(name).GetString()!);

    /// <summary>A hex expected-result field, decoded.</summary>
    public byte[] ExpectedHex(string name) => Convert.FromHexString(Expected.GetProperty(name).GetString()!);

    /// <summary>A string group property, or null when the group does not carry it.</summary>
    public string? GroupString(string name) =>
        Group.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    /// <summary>A boolean group property, or null when the group does not carry it.</summary>
    public bool? GroupBool(string name) =>
        Group.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : null;

    /// <summary>Whether the prompt carries a field (e.g. <c>context</c>, <c>mu</c>, <c>rnd</c>).</summary>
    public bool HasPrompt(string name) => Prompt.TryGetProperty(name, out _);
}

/// <summary>
/// Loads the vendored NIST ACVP vectors under <c>TestVectors/Nist/{vectorSet}/</c>, joining
/// <c>prompt.json</c> to <c>expectedResults.json</c> on (tgId, tcId). Provenance: see the README there.
/// </summary>
public static class AcvpVectorSet
{
    public const string MlDsaKeyGen = "ML-DSA-keyGen-FIPS204";
    public const string MlDsaSigGen = "ML-DSA-sigGen-FIPS204";
    public const string MlDsaSigVer = "ML-DSA-sigVer-FIPS204";
    public const string MlKemKeyGen = "ML-KEM-keyGen-FIPS203";
    public const string MlKemEncapDecap = "ML-KEM-encapDecap-FIPS203";

    public static readonly string[] All = [MlDsaKeyGen, MlDsaSigGen, MlDsaSigVer, MlKemKeyGen, MlKemEncapDecap];

    private static readonly Dictionary<string, IReadOnlyList<AcvpCase>> Cache = new();
    private static readonly Lock CacheLock = new();

    public static IReadOnlyList<AcvpCase> Load(string vectorSet)
    {
        lock (CacheLock)
        {
            if (Cache.TryGetValue(vectorSet, out var cached))
                return cached;

            var dir = Path.Combine(AppContext.BaseDirectory, "TestVectors", "Nist", vectorSet);
            using var promptDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "prompt.json")));
            using var expectedDoc = JsonDocument.Parse(File.ReadAllBytes(Path.Combine(dir, "expectedResults.json")));

            var expected = new Dictionary<(int, int), JsonElement>();
            foreach (var g in expectedDoc.RootElement.GetProperty("testGroups").EnumerateArray())
            {
                var tgId = g.GetProperty("tgId").GetInt32();
                foreach (var t in g.GetProperty("tests").EnumerateArray())
                    expected[(tgId, t.GetProperty("tcId").GetInt32())] = t.Clone();
            }

            var cases = new List<AcvpCase>();
            foreach (var g in promptDoc.RootElement.GetProperty("testGroups").EnumerateArray())
            {
                var tgId = g.GetProperty("tgId").GetInt32();
                var group = g.Clone();
                foreach (var t in g.GetProperty("tests").EnumerateArray())
                {
                    var tcId = t.GetProperty("tcId").GetInt32();
                    if (!expected.TryGetValue((tgId, tcId), out var exp))
                        throw new InvalidDataException($"{vectorSet}: tgId {tgId} tcId {tcId} has no expected result");
                    cases.Add(new AcvpCase(tgId, tcId, group, t.Clone(), exp));
                }
            }

            Cache[vectorSet] = cases;
            return cases;
        }
    }

    public static AcvpCase Get(string vectorSet, int tcId) => Load(vectorSet).Single(c => c.TcId == tcId);
}
