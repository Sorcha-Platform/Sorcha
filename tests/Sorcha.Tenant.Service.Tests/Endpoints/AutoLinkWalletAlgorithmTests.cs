// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Sorcha.Tenant.Service.Tests.Infrastructure;
using Xunit;

namespace Sorcha.Tenant.Service.Tests.Endpoints;

/// <summary>
/// SEC-016: <c>POST /api/internal/participants/auto-link</c> records an EXISTING wallet's algorithm.
/// A missing one is refused; it used to be recorded as ED25519, mislabelling every other key.
/// </summary>
public class AutoLinkWalletAlgorithmTests
    : IClassFixture<TenantServiceWebApplicationFactory>, IAsyncLifetime
{
    private readonly TenantServiceWebApplicationFactory _factory;
    private HttpClient _serviceClient = null!;

    public AutoLinkWalletAlgorithmTests(TenantServiceWebApplicationFactory factory)
    {
        _factory = factory;
    }

    public async ValueTask InitializeAsync()
    {
        await _factory.SeedTestDataAsync();
        _serviceClient = _factory.CreateClient();
        _serviceClient.DefaultRequestHeaders.Add("X-Test-User-Id", Guid.NewGuid().ToString());
        _serviceClient.DefaultRequestHeaders.Add("X-Test-Token-Type", "service");
    }

    public ValueTask DisposeAsync()
    {
        _serviceClient?.Dispose();
        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("  ")]
    public async Task AutoLink_AlgorithmMissing_ReturnsBadRequest(string? algorithm)
    {
        var response = await _serviceClient.PostAsJsonAsync("/api/internal/participants/auto-link", new
        {
            userId = Guid.NewGuid(),
            organizationId = Guid.NewGuid(),
            walletAddress = "ws11qautolink",
            publicKey = Array.Empty<byte>(),
            algorithm,
        });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        (await response.Content.ReadAsStringAsync()).Should().Contain("Wallet algorithm is required");
    }
}
