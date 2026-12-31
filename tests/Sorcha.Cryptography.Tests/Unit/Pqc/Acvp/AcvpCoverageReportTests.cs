// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc.Acvp;

/// <summary>
/// Lists every vendored ACVP group and the disposition of every tcId in it — run at the wrapper,
/// run at the BouncyCastle primitive, or skipped with a reason — and pins the counts, so a skip can
/// never be a silent filter and a vector file that loads empty cannot pass vacuously.
/// </summary>
public sealed class AcvpCoverageReportTests(ITestOutputHelper output)
{
    /// <summary>(vector set, layer) to tcId count. Changing a number here means changing what is proved.</summary>
    private static readonly Dictionary<(string, AcvpLayer), int> PinnedCounts = new()
    {
        [(AcvpVectorSet.MlDsaKeyGen, AcvpLayer.Primitive)] = 25,
        [(AcvpVectorSet.MlDsaSigGen, AcvpLayer.Wrapper)] = 1,
        [(AcvpVectorSet.MlDsaSigGen, AcvpLayer.Primitive)] = 14,
        [(AcvpVectorSet.MlDsaSigGen, AcvpLayer.Skipped)] = 105,
        [(AcvpVectorSet.MlDsaSigVer, AcvpLayer.Wrapper)] = 1,
        [(AcvpVectorSet.MlDsaSigVer, AcvpLayer.Primitive)] = 14,
        [(AcvpVectorSet.MlDsaSigVer, AcvpLayer.Skipped)] = 45,
        [(AcvpVectorSet.MlKemKeyGen, AcvpLayer.Primitive)] = 25,
        [(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Primitive)] = 25,
        [(AcvpVectorSet.MlKemEncapDecap, AcvpLayer.Wrapper)] = 30,
    };

    [Fact]
    public void EveryAcvpGroupIsRunOrExplicitlySkipped()
    {
        var counts = new Dictionary<(string, AcvpLayer), int>();

        foreach (var set in AcvpVectorSet.All)
        {
            var cases = AcvpVectorSet.Load(set);
            cases.Should().NotBeEmpty($"{set} must load");

            foreach (var group in cases.GroupBy(c => c.TgId).OrderBy(g => g.Key))
            {
                var first = group.First();
                var parameterSet = first.GroupString("parameterSet");
                parameterSet.Should().BeOneOf(["ML-DSA-65", "ML-KEM-768"], $"{set} tgId {group.Key} is filtered to the deployed parameter sets");

                var describe = string.Join(", ", first.Group.EnumerateObject()
                    .Where(p => p.Name is not ("tests" or "tgId" or "parameterSet"))
                    .Select(p => $"{p.Name}={p.Value}"));
                output.WriteLine($"{set} tgId {group.Key} [{parameterSet}; {describe}] - {group.Count()} cases");

                foreach (var byDisposition in group
                    .GroupBy(c => AcvpClassifier.Classify(set, c))
                    .OrderBy(g => g.Key.Layer))
                {
                    var ids = byDisposition.Select(c => c.TcId).ToArray();
                    output.WriteLine($"    {byDisposition.Key.Layer,-9} {ids.Length,3}  tcId {Ranges(ids)}  - {byDisposition.Key.Reason}");

                    var key = (set, byDisposition.Key.Layer);
                    counts[key] = counts.GetValueOrDefault(key) + ids.Length;
                }
            }
        }

        output.WriteLine("");
        foreach (var (key, n) in counts.OrderBy(k => k.Key.Item1).ThenBy(k => k.Key.Item2))
            output.WriteLine($"TOTAL {key.Item1,-26} {key.Item2,-9} {n,3}");

        counts.Should().BeEquivalentTo(PinnedCounts);
    }

    private static string Ranges(int[] ids)
    {
        var parts = new List<string>();
        for (var i = 0; i < ids.Length; i++)
        {
            var start = ids[i];
            while (i + 1 < ids.Length && ids[i + 1] == ids[i] + 1)
                i++;
            parts.Add(start == ids[i] ? $"{start}" : $"{start}-{ids[i]}");
        }
        return string.Join(",", parts);
    }
}
