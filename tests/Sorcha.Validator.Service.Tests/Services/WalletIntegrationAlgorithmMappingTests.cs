// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Sorcha.Cryptography.Enums;
using Sorcha.Validator.Service.Services;
using Xunit;
using WalletAlgorithm = Sorcha.Validator.Service.Models.WalletAlgorithm;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11a: the Validator's own <see cref="WalletAlgorithm"/> enum (ED25519 = 1) is NOT a
/// <see cref="WalletNetworks"/> byte (ED25519 = 0x00, NISTP256 = 0x01). The local sign/verify paths used to
/// cast one to the other, handing an Ed25519 key to the P-256 provider. They resolve through the registry.
/// </summary>
public class WalletIntegrationAlgorithmMappingTests
{
    [Theory]
    [InlineData(WalletAlgorithm.ED25519, WalletNetworks.ED25519)]
    [InlineData(WalletAlgorithm.NISTP256, WalletNetworks.NISTP256)]
    [InlineData(WalletAlgorithm.RSA4096, WalletNetworks.RSA4096)]
    public void ToNetwork_ResolvesByName_NotByCast(WalletAlgorithm algorithm, WalletNetworks expected)
    {
        WalletIntegrationService.ToNetwork(algorithm).Should().Be((byte)expected);
        ((byte)algorithm).Should().NotBe((byte)expected, "the precondition this mapping exists for");
    }

    [Fact]
    public void ToNetwork_OfAnUndefinedValue_Throws() =>
        FluentActions.Invoking(() => WalletIntegrationService.ToNetwork((WalletAlgorithm)200))
            .Should().Throw<Exception>();
}
