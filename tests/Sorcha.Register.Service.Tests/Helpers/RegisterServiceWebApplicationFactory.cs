// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Collections.Concurrent;
using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Internal;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Moq;
using Sorcha.Register.Core.Events;
using Sorcha.Register.Models;
using Sorcha.Register.Service.Hubs;
using Sorcha.Register.Service.Services;
using Sorcha.Register.Storage.InMemory;
using Sorcha.ServiceClients.Peer;
using Sorcha.ServiceClients.Validator;
using StackExchange.Redis;

namespace Sorcha.Register.Service.Tests.Helpers;

/// <summary>
/// Custom <see cref="WebApplicationFactory{TEntryPoint}"/> that provides
/// required configuration values and test infrastructure for the Register Service test host.
/// </summary>
/// <remarks>
/// Fixes applied:
/// <list type="bullet">
///   <item><c>SystemWalletSigning:ValidatorId</c> — injected via environment variable</item>
///   <item><c>ConnectionStrings:redis</c> — dummy value to prevent Aspire startup failure</item>
///   <item><c>RegisterStorage:Type=InMemory</c> — use in-memory register storage</item>
///   <item>Authentication replaced with auto-authenticating test scheme</item>
///   <item>System register uses ledger-backed SystemRegisterService (no MongoDB dependency)</item>
///   <item>Redis dependencies (IConnectionMultiplexer) replaced with mock</item>
///   <item>Redis-backed services (IPendingRegistrationStore, IEventPublisher) replaced</item>
///   <item>External service clients (Validator, Peer) replaced with mocks</item>
/// </list>
/// </remarks>
public class RegisterServiceWebApplicationFactory : WebApplicationFactory<Program>
{
    // Required test config is set process-wide ONCE in the type initializer and
    // never cleared. Previously each instance set these in its constructor and
    // nulled them in Dispose; with xUnit running test classes in parallel, one
    // instance's Dispose could clear SystemWalletSigning:ValidatorId while another
    // instance's host was still starting, so AddSystemWalletSigning threw
    // "SystemWalletSigning:ValidatorId configuration is required" intermittently
    // (issue #904). These are test-only constants shared by every host in this
    // assembly, so setting them once and leaving them set is both race-free and
    // correct.
    static RegisterServiceWebApplicationFactory()
    {
        Environment.SetEnvironmentVariable(
            "SystemWalletSigning__ValidatorId", "test-validator-001");
        Environment.SetEnvironmentVariable(
            "ConnectionStrings__redis", "localhost:6379");
        // Force in-memory register storage (avoid MongoDB for main repo)
        Environment.SetEnvironmentVariable(
            "RegisterStorage__Type", "InMemory");
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");

        builder.ConfigureServices(services =>
        {
            // Replace authentication with auto-authenticating test scheme
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthHandler>("TestScheme", _ => { });

            // Replace Redis IConnectionMultiplexer with mock (prevents connection timeout)
            var mockRedis = new Mock<IConnectionMultiplexer>();
            var mockDatabase = new Mock<IDatabase>();
            mockRedis.Setup(r => r.GetDatabase(It.IsAny<int>(), It.IsAny<object>()))
                .Returns(mockDatabase.Object);
            mockRedis.Setup(r => r.IsConnected).Returns(false);
            ReplaceService<IConnectionMultiplexer>(services, _ => mockRedis.Object);

            // Replace Redis-backed pending registration store with in-memory impl
            ReplaceService<IPendingRegistrationStore>(services,
                _ => new InMemoryPendingRegistrationStore());

            // Replace event publisher/subscriber with in-memory implementations
            // that actually dispatch events end-to-end (required for SignalR tests)
            var inMemorySubscriber = new InMemoryEventSubscriber();
            var inMemoryPublisher = new InMemoryEventPublisher(inMemorySubscriber);
            ReplaceService<IEventPublisher>(services,
                _ => inMemoryPublisher);
            ReplaceService<IEventSubscriber>(services,
                _ => inMemorySubscriber);

            // Replace external service clients with mocks
            var mockValidatorClient = new Mock<IValidatorServiceClient>();
            mockValidatorClient
                .Setup(v => v.SubmitTransactionAsync(
                    It.IsAny<TransactionSubmission>(),
                    It.IsAny<CancellationToken>()))
                .ReturnsAsync(new TransactionSubmissionResult
                {
                    Success = true,
                    TransactionId = "test-tx-placeholder",
                    RegisterId = "test-reg-placeholder",
                    AddedAt = DateTimeOffset.UtcNow
                });
            ReplaceService<IValidatorServiceClient>(services,
                _ => mockValidatorClient.Object);

            var mockPeerClient = new Mock<IPeerServiceClient>();
            ReplaceService<IPeerServiceClient>(services,
                _ => mockPeerClient.Object);

            // Replace SignalR's Redis-backed HubLifetimeManager with the in-memory
            // DefaultHubLifetimeManager so RegisterEventBridgeService.PublishAsync
            // doesn't try to connect to a real Redis at runtime. The production
            // pipeline registers RedisHubLifetimeManager<RegisterHub> via
            // AddStackExchangeRedis — the IConnectionMultiplexer mock above doesn't
            // help because SignalR keeps its own multiplexer inside RedisOptions.
            // Tests against the in-memory backplane still receive hub events within
            // a single host (sufficient for the SignalRHubTests in this project).
            // Cross-replica fan-out tests live in Sorcha.Integration.Tests/MultiNode
            // and gate on SORCHA_MULTINODE=1, so they're unaffected by this override.
            services.RemoveAll(typeof(HubLifetimeManager<RegisterHub>));
            services.AddSingleton<HubLifetimeManager<RegisterHub>, DefaultHubLifetimeManager<RegisterHub>>();
        });
    }

    private static void ReplaceService<T>(IServiceCollection services, Func<IServiceProvider, T> factory)
        where T : class
    {
        var descriptors = services.Where(d => d.ServiceType == typeof(T)).ToList();
        foreach (var descriptor in descriptors)
        {
            services.Remove(descriptor);
        }

        services.AddSingleton(factory);
    }
}

/// <summary>
/// Test authentication handler that auto-authenticates all requests.
/// </summary>
internal class TestAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public TestAuthHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        // Opt-in overrides so a test can present a USER token (default: a service token). Absent
        // headers leave the principal exactly as every existing test expects it.
        var tokenType = Request.Headers.TryGetValue("X-Test-Token-Type", out var tt) ? tt.ToString() : "service";
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, "test-user"),
            new Claim(ClaimTypes.Name, "Test User"),
            new Claim("sub", "test-user"),
            new Claim("org_id", Request.Headers.TryGetValue("X-Test-Org-Id", out var org) ? org.ToString() : "test-org-001"),
            new Claim("token_type", tokenType)
        };
        if (Request.Headers.TryGetValue("X-Test-Roles", out var roles))
        {
            foreach (var role in roles.ToString().Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                claims.Add(new Claim(ClaimTypes.Role, role));
            }
        }

        // Spec 136: inject the installation tier audiences so the extended RequireService (and any
        // tier-gated endpoint) accepts this test principal. Resolved from the host's SorchaAudiences.
        var audiences = Microsoft.Extensions.DependencyInjection.ServiceProviderServiceExtensions
            .GetService<Sorcha.ServiceDefaults.Auth.SorchaAudiences>(Context.RequestServices)
            ?? new Sorcha.ServiceDefaults.Auth.SorchaAudiences(installationName: null);
        // X-Test-Tier (consumer|platform|service): carry only that tier's audience, as a real token does.
        IReadOnlyList<string> tierAudiences = Request.Headers.TryGetValue("X-Test-Tier", out var tier)
            ? new[] { audiences.For(Enum.Parse<Sorcha.ServiceDefaults.Auth.Tier>(tier.ToString(), ignoreCase: true)) }
            : audiences.All;
        foreach (var aud in tierAudiences)
        {
            claims.Add(new Claim("aud", aud));
        }

        var identity = new ClaimsIdentity(claims, "TestScheme");
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, "TestScheme");

        return Task.FromResult(AuthenticateResult.Success(ticket));
    }
}

/// <summary>
/// In-memory implementation of <see cref="IPendingRegistrationStore"/> for testing.
/// </summary>
internal class InMemoryPendingRegistrationStore : IPendingRegistrationStore
{
    private readonly ConcurrentDictionary<string, PendingRegistration> _store = new();

    public void Add(string registerId, PendingRegistration registration)
        => _store[registerId] = registration;

    public bool TryRemove(string registerId, out PendingRegistration? registration)
        => _store.TryRemove(registerId, out registration);

    public bool Exists(string registerId)
        => _store.ContainsKey(registerId);

    public void CleanupExpired()
    {
        // No-op for testing — in-memory store has no TTL mechanism
    }
}

