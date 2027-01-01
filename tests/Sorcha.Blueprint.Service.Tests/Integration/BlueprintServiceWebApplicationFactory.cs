// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.OutputCaching;
using Microsoft.Extensions.Caching.Distributed;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using AuthenticationOptions = Microsoft.AspNetCore.Authentication.AuthenticationOptions;
using Moq;
using Moq.Protected;
using Sorcha.ServiceClients.Participant;
using Sorcha.ServiceClients.Wallet;
using Sorcha.ServiceClients.Register;
using StackExchange.Redis;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;

namespace Sorcha.Blueprint.Service.Tests.Integration;

/// <summary>
/// Custom WebApplicationFactory for integration testing that configures
/// in-memory services and mock HTTP clients
/// </summary>
public class BlueprintServiceWebApplicationFactory : WebApplicationFactory<Program>
{
    /// <summary>The one test register whose crypto policy does NOT opt in to classical key wrapping.</summary>
    public const string PqcOnlyRegisterId = "register-pqc-only";

    public Mock<HttpMessageHandler> MockWalletHttpHandler { get; } = new();
    public Mock<HttpMessageHandler> MockRegisterHttpHandler { get; } = new();

    /// <summary>#1648: records refusal reports so tests can assert a refusal was audited.</summary>
    public Mock<Sorcha.ServiceClients.Audit.IRefusalAuditClient> MockRefusalAudit { get; } = new();

    /// <summary>The owner id (NameIdentifier) the <see cref="TestAuthenticationHandler"/> principal carries.</summary>
    public const string TestPrincipalOwnerId = "00000000-0000-0000-0000-000000000123";

    /// <summary>The single wallet the test principal owns, per the owner-keyed lookup mock.</summary>
    public const string TestOwnedWalletAddress = "ws1qtestowned00000000000000000000000000000";

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        // Add test configuration for Redis connection string
        builder.ConfigureAppConfiguration((context, config) =>
        {
            // Add test configuration with Redis connection string to satisfy Aspire requirements
            config.AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:redis"] = "localhost:6379,abortConnect=false"
            });
        });

        builder.ConfigureServices(services =>
        {
            // The .NET default BackgroundServiceExceptionBehavior is StopHost. Blueprint's background
            // services crash inside the test host (no Mongo, no Redis stream), and the first crash
            // stops the host and disposes the SHARED server — so every test in a class that happens to
            // run after that moment fails with ObjectDisposedException(IServiceProvider). Whether a
            // test runs before or after it is a scheduling race: adding an unrelated test class to the
            // assembly was enough to flip 45 tests red (#1759). SignalRIntegrationTests and
            // ChatHubIntegrationTests each worked around this locally; it belongs here, once.
            services.Configure<HostOptions>(opt =>
                opt.BackgroundServiceExceptionBehavior = BackgroundServiceExceptionBehavior.Ignore);

            // Remove the real Redis output caching
            services.RemoveAll<IDistributedCache>();

            // Add in-memory distributed cache
            services.AddDistributedMemoryCache();

            // Remove Redis-based output cache store and replace with no-op
            services.RemoveAll<IOutputCacheStore>();
            services.AddSingleton<IOutputCacheStore, NoOpOutputCacheStore>();

            // Remove Redis connection multiplexer and replace with mock
            // (required by SignalR backplane wiring and other Redis-dependent services)
            services.RemoveAll<IConnectionMultiplexer>();
            var mockMultiplexer = new Mock<IConnectionMultiplexer>();
            var mockSubscriber = new Mock<ISubscriber>();
            mockMultiplexer.Setup(m => m.GetSubscriber(It.IsAny<object>())).Returns(mockSubscriber.Object);
            services.AddSingleton<IConnectionMultiplexer>(mockMultiplexer.Object);

            // Remove the real HTTP clients for Wallet and Register services
            // and add mock implementations
            RemoveHttpClientServices(services);
            AddMockHttpClients(services);

            // Surface HubException messages from server to client during integration tests so
            // assertions like `.WithMessage("*empty*")` can match. Production keeps the default
            // (false) — see Program.cs AddSignalR — to avoid leaking server-side error detail.
            services.Configure<Microsoft.AspNetCore.SignalR.HubOptions>(opt =>
            {
                opt.EnableDetailedErrors = true;
            });

            // Remove existing authentication to replace with test authentication
            services.RemoveAll<IConfigureOptions<AuthenticationOptions>>();
            services.RemoveAll<IPostConfigureOptions<AuthenticationOptions>>();

            // Configure test authentication to bypass JWT validation
            services.AddAuthentication(options =>
            {
                options.DefaultAuthenticateScheme = "TestScheme";
                options.DefaultChallengeScheme = "TestScheme";
                options.DefaultScheme = "TestScheme";
            })
            .AddScheme<AuthenticationSchemeOptions, TestAuthenticationHandler>("TestScheme", _ => { });
        });

        builder.UseEnvironment("Testing");
    }

    private void RemoveHttpClientServices(IServiceCollection services)
    {
        // Remove existing HttpClient registrations for our service clients
        var walletClientDescriptor = services.FirstOrDefault(
            d => d.ServiceType == typeof(IWalletServiceClient));
        if (walletClientDescriptor != null)
        {
            services.Remove(walletClientDescriptor);
        }

        var registerClientDescriptor = services.FirstOrDefault(
            d => d.ServiceType == typeof(IRegisterServiceClient));
        if (registerClientDescriptor != null)
        {
            services.Remove(registerClientDescriptor);
        }

        var participantClientDescriptor = services.FirstOrDefault(
            d => d.ServiceType == typeof(IParticipantServiceClient));
        if (participantClientDescriptor != null)
        {
            services.Remove(participantClientDescriptor);
        }
    }

    private void AddMockHttpClients(IServiceCollection services)
    {
        // Setup default mock responses for wallet service
        SetupDefaultWalletResponses();

        // Setup default mock responses for register service
        SetupDefaultRegisterResponses();

        // Create mock wallet service client
        var mockWalletClient = new Mock<IWalletServiceClient>();
        mockWalletClient
            .Setup(x => x.EncryptPayloadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string wallet, byte[] data, CancellationToken _) =>
                Encoding.UTF8.GetBytes($"encrypted-for-{wallet}"));

        mockWalletClient
            .Setup(x => x.DecryptPayloadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string wallet, byte[] data, CancellationToken _) => data);

        mockWalletClient
            .Setup(x => x.GetWalletAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string address, CancellationToken _) => new WalletInfo
            {
                Address = address,
                Name = "Test Wallet",
                PublicKey = "test-public-key",
                Algorithm = "ED25519",
                Status = "Active",
                Owner = "test-owner",
                Tenant = "test-tenant",
                CreatedAt = DateTime.UtcNow.AddDays(-1),
                UpdatedAt = DateTime.UtcNow
            });

        // Owner-keyed wallet lookup — used by ParticipantWalletResolver's fallback (the test principal
        // carries no wallet_address claim). The TestAuthenticationHandler's NameIdentifier is the owner
        // key, so a wallet resolves for that owner and for no one else. Lets the #1213 catalogue
        // ownership gate be exercised: the caller "owns" TestOwnedWalletAddress and nothing else.
        mockWalletClient
            .Setup(x => x.GetWalletsByOwnerAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string owner, CancellationToken _) =>
                owner == TestPrincipalOwnerId
                    ? new List<WalletInfo>
                    {
                        new WalletInfo
                        {
                            Address = TestOwnedWalletAddress,
                            Name = "Owned Wallet", PublicKey = "pk", Algorithm = "ED25519",
                            Status = "Active", Owner = owner, Tenant = "test-tenant",
                        }
                    }
                    : new List<WalletInfo>());

        // Mock VerifySignatureAsync - required for action submission signature verification
        mockWalletClient
            .Setup(x => x.VerifySignatureAsync(
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(true);

        // Mock SignTransactionAsync - required for action submission
        mockWalletClient
            .Setup(x => x.SignTransactionAsync(
                It.IsAny<string>(),
                It.IsAny<byte[]>(),
                It.IsAny<string?>(),
                It.IsAny<bool>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string wallet, byte[] data, string? derivationPath, bool prehashed, CancellationToken _) =>
                new WalletSignResult
                {
                    Signature = Encoding.UTF8.GetBytes("test-signature"),
                    PublicKey = Encoding.UTF8.GetBytes("test-public-key"),
                    SignedBy = wallet,
                    Algorithm = "ED25519"
                });

        // Create mock register service client
        var mockRegisterClient = new Mock<IRegisterServiceClient>();

        // Feature 195 — the register assigns a definition's identity, so a publish that returns
        // nothing is a FAILED publish. An unconfigured mock returns null and the endpoint answers
        // 400, which is correct behaviour rather than a test-harness quirk: a definition recorded
        // locally with no ledger identity is resolvable here and nowhere else.
        mockRegisterClient
            .Setup(x => x.PublishBlueprintToRegisterAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync((string registerId, string blueprintId, string json, string _, CancellationToken _) =>
                new BlueprintPublicationResult
                {
                    PublicationTxId = Sorcha.Blueprint.Models.Canonical.BlueprintPublicationId
                        .ComputeFromDefinition(registerId, blueprintId, json)
                });

        mockRegisterClient
            .Setup(x => x.SubmitTransactionAsync(It.IsAny<string>(), It.IsAny<Sorcha.Register.Models.TransactionModel>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string regId, Sorcha.Register.Models.TransactionModel tx, CancellationToken _) =>
            {
                tx.TxId ??= Guid.NewGuid().ToString();
                return tx;
            });

        mockRegisterClient
            .Setup(x => x.GetTransactionAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string regId, string txId, CancellationToken _) => new Sorcha.Register.Models.TransactionModel
            {
                TxId = txId,
                RegisterId = regId,
                SenderWallet = "wallet-test",
                TimeStamp = DateTime.UtcNow
            });

        mockRegisterClient
            .Setup(x => x.GetRegisterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string regId, CancellationToken _) => new Sorcha.Register.Models.Register
            {
                Id = regId,
                Name = "Test Register",
                Status = Sorcha.Register.Models.Enums.RegisterStatus.Online
            });

        // SEC-016 PR 9 review: the legacy POST /api/actions/ path now wraps classically only on a DevMode
        // register or one that opts in. The pre-existing legacy-path tests wrap classically, so every
        // test register opts in EXCEPT PqcOnlyRegisterId, on which the refusal is tested.
        mockRegisterClient
            .Setup(x => x.GetCryptoPolicyAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string regId, CancellationToken _) => new Sorcha.Register.Models.CryptoPolicy
            {
                AllowClassicalKeyWrap = !string.Equals(regId, PqcOnlyRegisterId, StringComparison.Ordinal)
            });

        // Feature 142 — the test principal (org_id ...456) must hold a publish-governance role on
        // any target register so the publish endpoint's server-side governance hard gate (FR-027)
        // passes for the existing publish-path integration tests. The PublishGate matches the
        // caller against the roster subject by substring, so embedding the org id in the subject
        // makes this principal an Owner.
        mockRegisterClient
            .Setup(x => x.GetGovernanceRosterAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string regId, CancellationToken _) => GovernanceRosterLookup.Found(new GovernanceRosterResponse
            {
                RegisterId = regId,
                MemberCount = 1,
                Members =
                {
                    new RosterMember
                    {
                        Subject = "did:sorcha:org:00000000-0000-0000-0000-000000000456",
                        Role = "Owner",
                        Algorithm = "ED25519",
                        GrantedAt = DateTimeOffset.UtcNow,
                    }
                }
            }));

        // Create mock participant service client
        var mockParticipantClient = new Mock<IParticipantServiceClient>();
        mockParticipantClient
            .Setup(x => x.GetByUserAndOrgAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ParticipantInfo
            {
                Id = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                OrganizationId = Guid.NewGuid(),
                DisplayName = "Test Participant",
                Email = "test@example.com",
                Status = "Active"
            });

        mockParticipantClient
            .Setup(x => x.GetLinkedWalletsAsync(It.IsAny<Guid>(), It.IsAny<bool>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<LinkedWalletInfo>
            {
                new LinkedWalletInfo
                {
                    Id = Guid.NewGuid(),
                    WalletAddress = "0x1234567890abcdef",
                    Algorithm = "ED25519",
                    Status = "Active"
                }
            });

        mockParticipantClient
            .Setup(x => x.GetByWalletAddressAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ParticipantInfo
            {
                Id = Guid.NewGuid(),
                UserId = Guid.NewGuid(),
                OrganizationId = Guid.NewGuid(),
                DisplayName = "Test Participant",
                Email = "test@example.com",
                Status = "Active"
            });

        // Register mock clients
        services.AddSingleton<IWalletServiceClient>(mockWalletClient.Object);
        services.AddSingleton<IRegisterServiceClient>(mockRegisterClient.Object);
        services.AddSingleton<IParticipantServiceClient>(mockParticipantClient.Object);

        // #1648: refusal reports go to the Tenant Service, which does not run here.
        services.RemoveAll<Sorcha.ServiceClients.Audit.IRefusalAuditClient>();
        services.AddSingleton<Sorcha.ServiceClients.Audit.IRefusalAuditClient>(MockRefusalAudit.Object);

        // The publish gate resolves an Administrator's org wallet via Tenant when no cheaper roster
        // match holds. There is no Tenant here, so a refused publish would spend its time retrying a
        // host that does not exist. Resolve to "no wallet" (the gate's fail-closed branch) instead.
        services.RemoveAll<Sorcha.ServiceClients.OrgInfo.IOrgInfoClient>();
        services.AddSingleton(Mock.Of<Sorcha.ServiceClients.OrgInfo.IOrgInfoClient>());

        // Feature 142 — the existing publish-path integration tests do not run a rehearsal, so
        // replace the rehearsal-pass store with a stub that always reports a matching pass. This
        // keeps the publish soft gate (FR-032) satisfied for tests that exercise publish/execute
        // flows rather than the gate itself (the gate has dedicated unit coverage in PublishGateTests).
        services.RemoveAll<Sorcha.Blueprint.Service.Storage.IRehearsalPassStore>();
        services.AddSingleton<Sorcha.Blueprint.Service.Storage.IRehearsalPassStore, AlwaysPassRehearsalPassStore>();
    }

    private void SetupDefaultWalletResponses()
    {
        // Default encrypt response
        MockWalletHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.PathAndQuery.Contains("/encrypt")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new
                {
                    EncryptedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes("encrypted-test-data")),
                    RecipientAddress = "wallet-test",
                    EncryptedAt = DateTime.UtcNow
                };
                return CreateJsonResponse(response);
            });

        // Default decrypt response
        MockWalletHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.PathAndQuery.Contains("/decrypt")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new
                {
                    DecryptedPayload = Convert.ToBase64String(Encoding.UTF8.GetBytes("{}")),
                    DecryptedBy = "wallet-test",
                    DecryptedAt = DateTime.UtcNow
                };
                return CreateJsonResponse(response);
            });

        // Default sign response
        MockWalletHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.RequestUri.PathAndQuery.Contains("/sign")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new
                {
                    Signature = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-signature")),
                    SignedBy = "wallet-test",
                    SignedAt = DateTime.UtcNow
                };
                return CreateJsonResponse(response);
            });

        // Default get wallet response
        MockWalletHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.Method == HttpMethod.Get &&
                    req.RequestUri.PathAndQuery.Contains("/wallets/")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new WalletInfo
                {
                    Address = "wallet-test",
                    Name = "Test Wallet",
                    PublicKey = "test-public-key",
                    Algorithm = "ED25519",
                    Status = "Active",
                    Owner = "test-owner",
                    Tenant = "test-tenant",
                    CreatedAt = DateTime.UtcNow.AddDays(-1),
                    UpdatedAt = DateTime.UtcNow
                };
                return CreateJsonResponse(response);
            });
    }

    private void SetupDefaultRegisterResponses()
    {
        // Default submit transaction response
        MockRegisterHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.Method == HttpMethod.Post &&
                    req.RequestUri.PathAndQuery.Contains("/transactions")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new Sorcha.Register.Models.TransactionModel
                {
                    TxId = Guid.NewGuid().ToString(),
                    RegisterId = "test-register",
                    SenderWallet = "wallet-test",
                    TimeStamp = DateTime.UtcNow
                };
                return CreateJsonResponse(response, HttpStatusCode.Created);
            });

        // Default get transaction response
        MockRegisterHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.Method == HttpMethod.Get &&
                    req.RequestUri.PathAndQuery.Contains("/transactions/")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new Sorcha.Register.Models.TransactionModel
                {
                    TxId = "tx-123",
                    RegisterId = "test-register",
                    SenderWallet = "wallet-test",
                    TimeStamp = DateTime.UtcNow
                };
                return CreateJsonResponse(response);
            });

        // Default get register response
        MockRegisterHttpHandler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.Is<HttpRequestMessage>(req =>
                    req.RequestUri != null &&
                    req.Method == HttpMethod.Get &&
                    req.RequestUri.PathAndQuery.Contains("/registers/")),
                ItExpr.IsAny<CancellationToken>())
            .ReturnsAsync((HttpRequestMessage req, CancellationToken ct) =>
            {
                var response = new Sorcha.Register.Models.Register
                {
                    Id = "test-register",
                    Name = "Test Register",
                    Status = Sorcha.Register.Models.Enums.RegisterStatus.Online
                };
                return CreateJsonResponse(response);
            });
    }

    private static HttpResponseMessage CreateJsonResponse<T>(T content, HttpStatusCode statusCode = HttpStatusCode.OK)
    {
        var json = JsonSerializer.Serialize(content, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        return new HttpResponseMessage(statusCode)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json")
        };
    }
}

/// <summary>
/// No-op output cache store for testing that doesn't require Redis
/// </summary>
internal class NoOpOutputCacheStore : IOutputCacheStore
{
    public ValueTask EvictByTagAsync(string tag, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }

    public ValueTask<byte[]?> GetAsync(string key, CancellationToken cancellationToken)
    {
        return ValueTask.FromResult<byte[]?>(null);
    }

    public ValueTask SetAsync(string key, byte[] value, string[]? tags, TimeSpan validFor, CancellationToken cancellationToken)
    {
        return ValueTask.CompletedTask;
    }
}

/// <summary>
/// Test authentication handler that authenticates all requests with a test user.
/// </summary>
internal class TestAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    public TestAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder)
        : base(options, logger, encoder)
    {
    }

    protected override Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        var claims = new List<Claim>
        {
            new Claim(ClaimTypes.NameIdentifier, "00000000-0000-0000-0000-000000000123"),
            new Claim(ClaimTypes.Name, "Test User"),
            new Claim(ClaimTypes.Role, "Administrator"),
            new Claim("org_id", "00000000-0000-0000-0000-000000000456"),
            new Claim("tenant_id", "test-tenant-789"),
            new Claim("can_publish_blueprint", "true"),
            new Claim("token_type", "service")
        };

        // Spec 136: inject all four installation tier audiences (resolved from the host's configured
        // SorchaAudiences) so tier-gated endpoints — including the extended RequireService — accept this test principal.
        var audiences = Context.RequestServices.GetService<Sorcha.ServiceDefaults.Auth.SorchaAudiences>()
            ?? new Sorcha.ServiceDefaults.Auth.SorchaAudiences(installationName: null);
        foreach (var aud in audiences.All)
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
/// Feature 142 test stub — an <see cref="Sorcha.Blueprint.Service.Storage.IRehearsalPassStore"/>
/// that always reports a matching rehearsal pass, so the publish soft gate is satisfied for
/// integration tests that exercise publish/execute flows rather than the gate itself.
/// </summary>
internal sealed class AlwaysPassRehearsalPassStore : Sorcha.Blueprint.Service.Storage.IRehearsalPassStore
{
    public Task<Sorcha.Blueprint.Service.Models.RehearsalPass> RecordAsync(
        Sorcha.Blueprint.Service.Models.RehearsalPass pass, CancellationToken cancellationToken = default)
        => Task.FromResult(pass);

    public Task<Sorcha.Blueprint.Service.Models.RehearsalPass?> GetLatestAsync(
        string blueprintId, string execDefHash, CancellationToken cancellationToken = default)
        => Task.FromResult<Sorcha.Blueprint.Service.Models.RehearsalPass?>(new Sorcha.Blueprint.Service.Models.RehearsalPass
        {
            BlueprintId = blueprintId,
            ExecDefHash = execDefHash,
            RehearsedAt = DateTimeOffset.UtcNow,
            RehearsedByPlatformUserId = Guid.Empty,
            SandboxRegisterId = "test-sandbox",
        });
}
