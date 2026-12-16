// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Diagnostics.Metrics;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.ServiceClients.Register;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Sorcha.Validator.Service.Services.Interfaces;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// An idle register must cost a queue-count check per tick and nothing more. Resolving
/// <see cref="IDocketBuilder"/> first built the Register and Wallet clients for every register on every
/// tick, which on n1 was about 1,800 client constructions (and log lines) a minute with no work to do.
/// </summary>
public sealed class DocketBuildTriggerIdleTests
{
    private const string RegisterId = "reg-idle";

    [Theory]
    [InlineData(0, false)]
    [InlineData(1, true)]
    public async Task Tick_ResolvesDocketBuilder_OnlyWhenTransactionsAreWaiting(int queued, bool expectResolved)
    {
        var builderResolutions = 0;
        var secondCheck = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var checks = 0;

        var registry = new Mock<IRegisterMonitoringRegistry>();
        registry.Setup(r => r.GetAll()).Returns([RegisterId]);

        var registerClient = new Mock<IRegisterServiceClient>();
        registerClient.Setup(c => c.GetRegisterHeightAsync(RegisterId, It.IsAny<CancellationToken>())).ReturnsAsync(1);

        var queue = new Mock<IVerifiedTransactionQueue>();
        queue.Setup(q => q.GetCount(RegisterId)).Returns(() =>
        {
            // By the second check, the first tick has run to completion.
            if (Interlocked.Increment(ref checks) == 2)
            {
                secondCheck.TrySetResult();
            }

            return queued;
        });

        var services = new ServiceCollection();
        services.AddMetrics();
        services.AddSingleton(registerClient.Object);
        services.AddSingleton(queue.Object);
        services.AddSingleton(Mock.Of<ITransactionPoolPoller>());
        services.AddScoped(_ =>
        {
            Interlocked.Increment(ref builderResolutions);
            return Mock.Of<IDocketBuilder>();
        });
        await using var provider = services.BuildServiceProvider();

        using var sut = new DocketBuildTriggerService(
            provider.GetRequiredService<IServiceScopeFactory>(),
            registry.Object,
            Options.Create(new DocketBuildConfiguration { TimeThreshold = TimeSpan.FromSeconds(1) }),
            Options.Create(new ValidatorConfiguration { SystemWalletAddress = "test-addr" }),
            Mock.Of<ISystemWalletProvider>(),
            new ValidatorMempoolMetrics(provider.GetRequiredService<IMeterFactory>()),
            NullLogger<DocketBuildTriggerService>.Instance);

        await sut.StartAsync(CancellationToken.None);
        await secondCheck.Task.WaitAsync(TimeSpan.FromSeconds(20));
        await sut.StopAsync(CancellationToken.None);

        (builderResolutions > 0).Should().Be(expectResolved);
    }
}
