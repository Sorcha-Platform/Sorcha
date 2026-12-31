// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Sorcha.Register.Service.Tests.Helpers;
using Xunit;

namespace Sorcha.Register.Service.Tests.Endpoints;

/// <summary>
/// SEC-016 D11 — the ZK inclusion-proof endpoints (hand-built Pedersen/Schnorr on secp256k1)
/// are not mapped unless <c>ZkProofs:Enabled</c> is true. The plain Merkle inclusion-proof
/// endpoints are a different surface and are unaffected.
/// </summary>
[Collection("RegisterWebApp")]
public class ZkProofEndpointsFlagTests : IClassFixture<RegisterServiceWebApplicationFactory>
{
    private readonly RegisterServiceWebApplicationFactory _factory;

    public ZkProofEndpointsFlagTests(RegisterServiceWebApplicationFactory factory) => _factory = factory;

    private static readonly object InclusionBody = new { txId = "short", docketId = "1" };

    private static readonly object VerifyBody = new
    {
        docketId = "1",
        merkleRoot = "00",
        commitment = "AA==",
        proofData = "AA==",
        verificationKey = "AA==",
        merkleProofPath = Array.Empty<object>()
    };

    [Fact]
    public async Task ZkRoutes_ByDefault_AreNotMapped()
    {
        var client = _factory.CreateClient();

        var generate = await client.PostAsJsonAsync("/api/registers/any-register/proofs/inclusion", InclusionBody);
        var verify = await client.PostAsJsonAsync("/api/registers/any-register/proofs/verify-inclusion", VerifyBody);

        generate.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await generate.Content.ReadAsStringAsync()).Should().BeEmpty("an unmapped route has no body; an endpoint 404 does");
        verify.StatusCode.Should().Be(HttpStatusCode.NotFound);
        (await verify.Content.ReadAsStringAsync()).Should().BeEmpty();
    }

    [Fact]
    public async Task ZkRoutes_WhenEnabled_AreMapped()
    {
        var client = _factory
            .WithWebHostBuilder(b => b.UseSetting("ZkProofs:Enabled", "true"))
            .CreateClient();
        // WithWebHostBuilder makes a separate host (own in-memory store), so no register exists there:
        // a MAPPED handler answers 404 with its own JSON body; an unmapped route answers an empty 404.
        var generate = await client.PostAsJsonAsync("/api/registers/no-such-register/proofs/inclusion", InclusionBody);
        var verify = await client.PostAsJsonAsync("/api/registers/no-such-register/proofs/verify-inclusion", VerifyBody);

        (await generate.Content.ReadAsStringAsync()).Should().Contain("Register not found");
        verify.StatusCode.Should().NotBe(HttpStatusCode.MethodNotAllowed);
        verify.StatusCode.Should().BeOneOf(HttpStatusCode.OK, HttpStatusCode.BadRequest);
    }
}
