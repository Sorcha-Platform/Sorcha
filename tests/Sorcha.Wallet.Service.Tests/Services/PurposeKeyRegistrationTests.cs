// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Core.Services.Implementation;
using Sorcha.Wallet.Service.Extensions;
using Sorcha.Wallet.Service.Services.Implementation;
using Xunit;

namespace Sorcha.Wallet.Service.Tests.Services;

/// <summary>
/// SEC-016 D5 = A: the Wallet Service must give <see cref="WalletManager"/> its wide plan. Without the
/// registration WalletManager falls back to the ledger plan (slots 100-103) and every new wallet is
/// silently created without its co-keys, which surfaces much later as a 409 on the first HAIP or
/// holder operation. Every other test builds the custodian by hand, so only this one sees the
/// registration.
/// </summary>
public class PurposeKeyRegistrationTests
{
    [Fact]
    public async Task AWalletCreatedThroughTheServiceContainer_HoldsEveryContextInTheServicePlan()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["EncryptionProvider:Type"] = "Local",
                ["EncryptionProvider:DefaultKeyId"] = "test-key"
            })
            .Build();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddWalletService(config);
        await using var provider = services.BuildServiceProvider();
        await using var scope = provider.CreateAsyncScope();

        var manager = scope.ServiceProvider.GetRequiredService<WalletManager>();
        var repository = scope.ServiceProvider.GetRequiredService<IWalletRepository>();

        var (wallet, _) = await manager.CreateWalletAsync("w", "ML-DSA-65", "owner-1", "tenant-1", wordCount: 12);

        (await repository.GetDerivedKeysAsync(wallet.Address))
            .Select(k => k.DerivationContext)
            .Should().BeEquivalentTo(new WalletServicePurposeKeyPlan().For("ML-DSA-65").Select(p => p.Context));
    }
}
