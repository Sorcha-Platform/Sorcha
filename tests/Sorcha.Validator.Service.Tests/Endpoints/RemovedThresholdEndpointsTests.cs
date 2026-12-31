// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace Sorcha.Validator.Service.Tests.Endpoints;

/// <summary>
/// SEC-016 / D10: BLS12-381 threshold signing was removed, not disabled. The routes must be
/// unmapped. A still-mapped route would answer 401/403 to an anonymous caller (it sat behind
/// RequireService); 404 proves it is gone.
/// </summary>
public class RemovedThresholdEndpointsTests : IClassFixture<WebApplicationFactory<Program>>
{
    private readonly WebApplicationFactory<Program> _factory;

    public RemovedThresholdEndpointsTests(WebApplicationFactory<Program> factory)
    {
        _factory = factory.WithWebHostBuilder(builder =>
            builder.ConfigureServices(services =>
                services.RemoveAll<Microsoft.Extensions.Hosting.IHostedService>()));
    }

    [Fact]
    public async Task ThresholdSetup_Post_Returns404()
    {
        using var client = _factory.CreateClient();

        var response = await client.PostAsJsonAsync("/api/v1/validators/threshold/setup", new { registerId = "r1" });

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ThresholdStatus_Get_Returns404()
    {
        using var client = _factory.CreateClient();

        var response = await client.GetAsync("/api/v1/validators/threshold/r1/status");

        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }
}
