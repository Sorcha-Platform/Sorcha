// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Sorcha.Cryptography.Utilities;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 PR 9 (design §3.4): the one rule deciding whether a key may be wrapped to a recipient key.
/// </summary>
public class KeyWrapEligibilityTests
{
    private const string Wallet = "ws1qrecipient";

    [Theory]
    [InlineData("ML-KEM-768", false)]
    [InlineData("ML_KEM_768", false)]
    [InlineData("ML-KEM-768", true)]
    [InlineData("ED25519", true)]
    [InlineData("NISTP256", true)]
    public void AKemKey_OrAClassicalKeyUnderAnOptIn_IsEligible(string algorithm, bool allowClassical)
    {
        KeyWrapEligibility.RefusalFor(Wallet, algorithm, allowClassical).Should().BeNull();
    }

    [Fact]
    public void AnEd25519Key_IsRefusedByDefault_NamingTheWallet()
    {
        var reason = KeyWrapEligibility.RefusalFor(Wallet, "ED25519", allowClassicalKeyWrap: false);

        reason.Should().StartWith(Wallet).And.Contain("does not allow classical key wrapping");
    }

    [Theory]
    [InlineData("NISTP256")]
    [InlineData("P-256")]
    [InlineData("ES256")]
    public void AP256Key_IsRefusedByDefault_WithTheP256Reason(string spelling)
    {
        KeyWrapEligibility.RefusalFor(Wallet, spelling, allowClassicalKeyWrap: false)
            .Should().Be(KeyWrapEligibility.P256HasNoEnvelopeKey(Wallet));
    }

    [Theory]
    [InlineData("ML-DSA-65")]
    [InlineData("SLH-DSA-128s")]
    public void ASignatureOnlyKey_IsRefused_EvenUnderAnOptIn(string algorithm)
    {
        KeyWrapEligibility.RefusalFor(Wallet, algorithm, allowClassicalKeyWrap: true)
            .Should().Contain("signature key");
    }

    [Fact]
    public void AnUnknownAlgorithm_IsRefused_NeverDefaulted()
    {
        KeyWrapEligibility.RefusalFor(Wallet, "X25519-MAYBE", allowClassicalKeyWrap: true).Should().Contain("unknown");
    }

    [Fact]
    public void NoEnvelopeKey_PicksTheP256Wording_ForAP256Wallet()
    {
        KeyWrapEligibility.NoEnvelopeKey(Wallet, "NISTP256").Should().Be(KeyWrapEligibility.P256HasNoEnvelopeKey(Wallet));
        KeyWrapEligibility.NoEnvelopeKey(Wallet, "ED25519").Should().Contain("holds no ML-KEM-768 envelope-encryption key");
        KeyWrapEligibility.NoEnvelopeKey(Wallet, null).Should().Contain("holds no ML-KEM-768 envelope-encryption key");
    }
}
