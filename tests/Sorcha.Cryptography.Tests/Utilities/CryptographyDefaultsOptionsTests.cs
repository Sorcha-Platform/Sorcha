// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;
using Sorcha.Cryptography.Configuration;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Extensions;
using Xunit;

namespace Sorcha.Cryptography.Tests.Utilities;

/// <summary>
/// SEC-016 PR 2 (T014): the default algorithm for new keys is a setting, validated against the
/// registry when the host starts. These tests start a real host, because the guarantee is that a bad
/// value stops the service before any key is created, not that it fails on first use.
/// </summary>
public class CryptographyDefaultsOptionsTests
{
    [Fact]
    public async Task HostStart_NoConfiguration_StartsWithTodaysDefaults()
    {
        using var host = BuildHost(new Dictionary<string, string?>());

        await host.StartAsync();

        var options = host.Services.GetRequiredService<IOptions<CryptographyDefaultsOptions>>().Value;
        options.DefaultSigningAlgorithm.Should().Be("ED25519", "Phase 1 keeps today's behaviour");
        options.ResolveSigningAlgorithm().Network.Should().Be(WalletNetworks.ED25519);
        options.DefaultEncryptionAlgorithm.Should().BeNull(
            "today every wrap uses the recipient's own algorithm; there is no single default");
        options.ResolveEncryptionAlgorithm().Should().BeNull();
        await host.StopAsync();
    }

    [Fact]
    public async Task HostStart_ReadmeJsonSnippet_StartsWithNoEncryptionDefault()
    {
        // The exact appsettings shape the Wallet Service README documents, through the JSON
        // provider (which hands a JSON null over as an empty string).
        const string json = """
            {
              "Cryptography": {
                "DefaultSigningAlgorithm": "ED25519",
                "DefaultEncryptionAlgorithm": null
              }
            }
            """;
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Configuration.AddJsonStream(new MemoryStream(System.Text.Encoding.UTF8.GetBytes(json)));
        builder.Services.AddCryptographyDefaults(builder.Configuration);
        using var host = builder.Build();

        await host.StartAsync();

        host.Services.GetRequiredService<IOptions<CryptographyDefaultsOptions>>().Value
            .ResolveEncryptionAlgorithm().Should().BeNull();
        await host.StopAsync();
    }

    [Theory]
    [InlineData("ML-DSA-65", null)]
    [InlineData("nistp256", "ML-KEM-768")]
    [InlineData("SLH-DSA-128s", "ED25519")]
    public async Task HostStart_ValidValues_Starts(string signing, string? encryption)
    {
        using var host = BuildHost(Settings(signing, encryption));

        var act = () => host.StartAsync();

        await act.Should().NotThrowAsync();
        await host.StopAsync();
    }

    [Theory]
    [InlineData("ED-25519")]
    [InlineData("")]
    [InlineData("0")] // a numeric enum value must never resolve to Ed25519
    [InlineData("BLS12-381")]
    public async Task HostStart_UnknownSigningDefault_FailsStartup(string signing)
    {
        using var host = BuildHost(Settings(signing, null));

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("Cryptography:DefaultSigningAlgorithm").And.Contain("not a known algorithm");
    }

    [Fact]
    public async Task HostStart_SigningDefaultIsAKem_FailsStartup()
    {
        using var host = BuildHost(Settings("ML-KEM-768", null));

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("cannot be used for Sign");
    }

    [Fact]
    public async Task HostStart_EncryptionDefaultCannotWrap_FailsStartup()
    {
        using var host = BuildHost(Settings("ED25519", "ML-DSA-65"));

        var act = () => host.StartAsync();

        (await act.Should().ThrowAsync<OptionsValidationException>())
            .Which.Message.Should().Contain("Cryptography:DefaultEncryptionAlgorithm")
            .And.Contain("cannot be used for KeyEncapsulation");
    }

    [Fact]
    public async Task HostStart_UnknownEncryptionDefault_FailsStartup()
    {
        using var host = BuildHost(Settings("ED25519", "X25519"));

        var act = () => host.StartAsync();

        await act.Should().ThrowAsync<OptionsValidationException>();
    }

    private static Dictionary<string, string?> Settings(string signing, string? encryption) => new()
    {
        ["Cryptography:DefaultSigningAlgorithm"] = signing,
        ["Cryptography:DefaultEncryptionAlgorithm"] = encryption,
    };

    private static IHost BuildHost(Dictionary<string, string?> settings)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings
        {
            DisableDefaults = true,
        });
        builder.Configuration.AddInMemoryCollection(settings);
        builder.Services.AddCryptographyDefaults(builder.Configuration);
        return builder.Build();
    }
}
