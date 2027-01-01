// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Xunit;

namespace Sorcha.Register.Models.Tests;

/// <summary>
/// SEC-016 PR 9 (design §3.4): <see cref="CryptoPolicy.AllowClassicalKeyWrap"/> sits in every genesis
/// and control payload, so it must not move the bytes of a policy that leaves it false.
/// </summary>
public class CryptoPolicyAllowClassicalKeyWrapTests
{
    private static CryptoPolicy Fixed() => new()
    {
        Version = 1,
        AcceptedSignatureAlgorithms = ["ED25519"],
        AcceptedEncryptionSchemes = ["ML-KEM-768"],
        AcceptedHashFunctions = ["SHA-256"],
        EffectiveFrom = new DateTime(2027, 1, 1, 0, 0, 0, DateTimeKind.Utc)
    };

    [Fact]
    public void AnUnsetFlag_IsOmitted_SoExistingPolicyBytesDoNotMove()
    {
        var json = JsonSerializer.Serialize(Fixed());

        json.Should().Be(
            "{\"version\":1,\"acceptedSignatureAlgorithms\":[\"ED25519\"],\"requiredSignatureAlgorithms\":[],"
            + "\"acceptedEncryptionSchemes\":[\"ML-KEM-768\"],\"acceptedHashFunctions\":[\"SHA-256\"],"
            + "\"enforcementMode\":\"Permissive\",\"effectiveFrom\":\"2027-01-01T00:00:00Z\",\"deprecatedAlgorithms\":[],"
            + "\"devMode\":false}");
    }

    [Fact]
    public void AnOptIn_IsWritten_AndRoundTrips()
    {
        var policy = Fixed();
        policy.AllowClassicalKeyWrap = true;

        var json = JsonSerializer.Serialize(policy);

        json.Should().EndWith(",\"devMode\":false,\"allowClassicalKeyWrap\":true}");
        JsonSerializer.Deserialize<CryptoPolicy>(json)!.AllowClassicalKeyWrap.Should().BeTrue();
    }

    [Fact]
    public void APolicyWrittenBeforeTheFlagExisted_ReadsAsPostQuantumOnly()
    {
        JsonSerializer.Deserialize<CryptoPolicy>(JsonSerializer.Serialize(Fixed()))!.AllowClassicalKeyWrap.Should().BeFalse();
        CryptoPolicy.CreateDefault().AllowClassicalKeyWrap.Should().BeFalse("new registers wrap post-quantum only");
    }
}
