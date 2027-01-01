// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Moq;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.Register.Service.Tests.Helpers;
using Sorcha.ServiceClients.OrgInfo;
using Microsoft.Extensions.Hosting;
using Xunit;

namespace Sorcha.Register.Service.Tests.Governance;

/// <summary>
/// SEC-016 PR 9 review, blocking finding 1: every route that makes the Register SIGN as the
/// register's governance signer (the roster Owner) is open only to a platform-tier administrator of
/// THAT organisation. Through the real endpoints; only the roster source and the Tenant's
/// org-to-wallet lookup are substituted.
/// </summary>
public class GovernanceSignerGateEndpointTests : IClassFixture<RegisterServiceWebApplicationFactory>
{
    private const string RegisterId = "aaaabbbbccccddddeeeeffff00001111";
    private const string OwnerWallet = "ws1qownerorganisationwallet";
    private static readonly Guid OwnerOrg = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid OtherOrg = Guid.Parse("99999999-8888-7777-6666-555555555555");

    private readonly WebApplicationFactory<Program> _factory;

    public GovernanceSignerGateEndpointTests(RegisterServiceWebApplicationFactory factory)
    {
        var roster = new Mock<IGovernanceRosterService>();
        roster.Setup(r => r.GetCurrentRosterAsync(RegisterId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AdminRoster
            {
                RegisterId = RegisterId,
                ControlRecord = new RegisterControlRecord
                {
                    RegisterId = RegisterId,
                    Name = "Gate",
                    Attestations = [new RegisterAttestation { Role = RegisterRole.Owner, Subject = $"did:sorcha:w:{OwnerWallet}" }]
                },
                LastControlTxId = new string('c', 64)
            });
        var orgInfo = new Mock<IOrgInfoClient>();
        orgInfo.Setup(o => o.ResolveCanonicalWalletAddressAsync(OwnerOrg, It.IsAny<CancellationToken>())).ReturnsAsync(OwnerWallet);
        orgInfo.Setup(o => o.ResolveCanonicalWalletAddressAsync(OtherOrg, It.IsAny<CancellationToken>())).ReturnsAsync("ws1qsomeotherorganisation");

        _factory = factory.WithWebHostBuilder(b => b.ConfigureServices(services =>
        {
            services.RemoveAll<IGovernanceRosterService>();
            services.AddSingleton(roster.Object);
            services.RemoveAll<IOrgInfoClient>();
            services.AddSingleton(orgInfo.Object);
        }));

        // The register exists here (DevMode, so disable-dev-mode has something to do).
        var repository = _factory.Services.GetRequiredService<Sorcha.Register.Core.Storage.IRegisterRepository>();
        if (repository.GetRegisterAsync(RegisterId).GetAwaiter().GetResult() is null)
        {
            repository.InsertRegisterAsync(new Register.Models.Register { Id = RegisterId, Name = "Gate", DevMode = true })
                .GetAwaiter().GetResult();
        }
    }

    public static TheoryData<string, string> Routes() => new()
    {
        { "POST", $"/api/registers/{RegisterId}/governance/crypto-policy" },
        { "POST", $"/api/registers/{RegisterId}/disable-dev-mode" },
        { "POST", $"/api/registers/{RegisterId}/governance/propose" },
    };

    private static object BodyFor(string route) => route.EndsWith("crypto-policy")
        ? new CryptoPolicy
        {
            Version = 2, AcceptedSignatureAlgorithms = ["ED25519"], AcceptedEncryptionSchemes = ["ML-KEM-768"],
            AcceptedHashFunctions = ["SHA-256"], AllowClassicalKeyWrap = true
        }
        : route.EndsWith("propose")
            ? new { operationType = "Add", proposerDid = $"did:sorcha:w:{OwnerWallet}", targetDid = "did:sorcha:w:ws1qnewadmin", targetRole = "Admin" }
            : new { };

    private async Task<HttpResponseMessage> CallAsync(string route, string tier, Guid org, string roles)
    {
        var client = _factory.CreateClient();
        var request = new HttpRequestMessage(HttpMethod.Post, route) { Content = JsonContent.Create(BodyFor(route)) };
        request.Headers.Add("X-Test-Token-Type", "user");
        request.Headers.Add("X-Test-Tier", tier);
        request.Headers.Add("X-Test-Org-Id", org.ToString());
        request.Headers.Add("X-Test-Roles", roles);
        return await client.SendAsync(request);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task AConsumerTierCaller_IsForbidden(string _, string route)
    {
        // Even of the owning organisation, and even an administrator: the consumer tier never governs.
        var response = await CallAsync(route, "consumer", OwnerOrg, "Administrator");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task AnotherOrganisationsAdministrator_IsForbidden(string _, string route)
    {
        var response = await CallAsync(route, "platform", OtherOrg, "Administrator");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await response.Content.ReadAsStringAsync()).Should().Contain("not-the-signing-organisation");
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task TheOwningOrganisationsNonAdministrator_IsForbidden(string _, string route)
    {
        var response = await CallAsync(route, "platform", OwnerOrg, "Member");

        response.StatusCode.Should().Be(HttpStatusCode.Forbidden);
    }

    [Theory]
    [MemberData(nameof(Routes))]
    public async Task TheOwningOrganisationsAdministrator_PassesTheGate(string _, string route)
    {
        var response = await CallAsync(route, "platform", OwnerOrg, "Administrator");

        // Past the gate the route does its own work (and may refuse for its own reasons, e.g. a
        // register that does not exist here); what matters is that the caller is not refused as a caller.
        response.StatusCode.Should().NotBe(HttpStatusCode.Forbidden);
        response.StatusCode.Should().NotBe(HttpStatusCode.Unauthorized);
    }
}

/// <summary>
/// The server-signed (ceremony Owner) approval gate and the ceremony-Owner branch of the signer gate,
/// over the real authorization policies.
/// </summary>
public class GovernanceSignerGateSystemAdminTests
{
    private const string SystemAdminOrg = "00000000-0000-0000-0000-000000000001";

    private static (Microsoft.AspNetCore.Authorization.IAuthorizationService Auth, Sorcha.ServiceDefaults.Auth.SorchaAudiences Audiences) Policies()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSorchaAuthorizationPolicies();
        var provider = services.BuildServiceProvider();
        return (provider.GetRequiredService<Microsoft.AspNetCore.Authorization.IAuthorizationService>(),
            provider.GetRequiredService<Sorcha.ServiceDefaults.Auth.SorchaAudiences>());
    }

    private static Microsoft.AspNetCore.Http.DefaultHttpContext Caller(
        Sorcha.ServiceDefaults.Auth.SorchaAudiences audiences, string org, string role, Sorcha.ServiceDefaults.Auth.Tier tier) => new()
    {
        User = new System.Security.Claims.ClaimsPrincipal(new System.Security.Claims.ClaimsIdentity(
        [
            new System.Security.Claims.Claim("org_id", org),
            new System.Security.Claims.Claim(System.Security.Claims.ClaimTypes.Role, role),
            new System.Security.Claims.Claim("aud", audiences.For(tier))
        ], "test"))
    };

    [Theory]
    [InlineData(SystemAdminOrg, "SystemAdmin", Sorcha.ServiceDefaults.Auth.Tier.Platform, true)]
    [InlineData(SystemAdminOrg, "Administrator", Sorcha.ServiceDefaults.Auth.Tier.Platform, false)]
    [InlineData("11111111-2222-3333-4444-555555555555", "SystemAdmin", Sorcha.ServiceDefaults.Auth.Tier.Platform, false)]
    [InlineData(SystemAdminOrg, "SystemAdmin", Sorcha.ServiceDefaults.Auth.Tier.Consumer, false)]
    public async Task AServerSignedApproval_IsForAPlatformSystemAdminOnly(string org, string role, Sorcha.ServiceDefaults.Auth.Tier tier, bool allowed)
    {
        var (auth, audiences) = Policies();

        var refusal = await Sorcha.Register.Service.Authorization.GovernanceSignerGate.RefuseUnlessSystemAdminAsync(
            Caller(audiences, org, role, tier), auth);

        (refusal is null).Should().Be(allowed);
    }

    [Theory]
    [InlineData("SystemAdmin", true)]
    [InlineData("Administrator", false)]
    public async Task ARegisterGovernedByTheCeremonyKey_IsActedForOnlyByASystemAdmin(string role, bool allowed)
    {
        var (auth, audiences) = Policies();
        var roster = new Mock<IGovernanceRosterService>();
        roster.Setup(r => r.GetCurrentRosterAsync("reg", It.IsAny<CancellationToken>())).ReturnsAsync(new AdminRoster
        {
            RegisterId = "reg",
            ControlRecord = new RegisterControlRecord
            {
                RegisterId = "reg", Name = "SSR",
                Attestations = [new RegisterAttestation { Role = RegisterRole.Owner, Subject = "did:sorcha:genesis:owner" }]
            }
        });

        var refusal = await Sorcha.Register.Service.Authorization.GovernanceSignerGate.RefuseUnlessSignerOrganisationAsync(
            Caller(audiences, SystemAdminOrg, role, Sorcha.ServiceDefaults.Auth.Tier.Platform), "reg",
            roster.Object, Mock.Of<IOrgInfoClient>(), auth, CancellationToken.None);

        (refusal is null).Should().Be(allowed);
    }
}
