// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Text.Json;

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;

using Sorcha.Register.Models;
using Sorcha.ServiceClients.Auth;
using Sorcha.ServiceClients.Register;

using Xunit;

namespace Sorcha.ServiceClients.Tests.Register;

/// <summary>
/// SEC-016 PR 10: the client hops of signer identity. <c>WriteDocketAsync</c> must put the proposer
/// signature on the wire (its private <c>WriteDocketRequest</c> mirrors the server's), and
/// <c>ReadDocketAsync</c> must read it back — the Peer verifies and replicates what this returns.
/// </summary>
public class RegisterServiceClientSignerIdentityTests
{
    private static readonly LedgerSignature Proposer = new()
    {
        Algorithm = "ML-DSA-65", PublicKey = "AQID", Signature = "BAUG",
    };

    [Fact]
    public async Task WriteDocketAsync_SendsTheProposerSignature()
    {
        string? body = null;
        var client = Client(async req =>
        {
            body = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        await client.WriteDocketAsync(Docket(Proposer));

        using var doc = JsonDocument.Parse(body!);
        var sig = doc.RootElement.EnumerateObject()
            .Single(p => p.Name.Equals("proposerSignature", StringComparison.OrdinalIgnoreCase)).Value;
        sig.EnumerateObject().ToDictionary(p => p.Name.ToLowerInvariant(), p => p.Value.GetString())
            .Should().BeEquivalentTo(new Dictionary<string, string?>
            {
                ["algorithm"] = "ML-DSA-65", ["publickey"] = "AQID", ["signature"] = "BAUG",
            });
    }

    [Fact]
    public async Task WriteDocketAsync_WithoutAProposerSignature_SendsNoElement()
    {
        string? body = null;
        var client = Client(async req =>
        {
            body = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        await client.WriteDocketAsync(Docket(null));

        body.Should().NotContainEquivalentOf("proposerSignature");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task WriteDocketAsync_SendsReplicatedFromPeer_OnlyWhenSet(bool replicated)
    {
        string? body = null;
        var client = Client(async req =>
        {
            body = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.Created);
        });

        await client.WriteDocketAsync(new DocketModel
        {
            DocketId = "d", RegisterId = "r", DocketNumber = 4, DocketHash = new string('e', 64),
            CreatedAt = DateTimeOffset.UtcNow, Transactions = [], ProposerValidatorId = "v",
            MerkleRoot = new string('f', 64), ReplicatedFromPeer = replicated,
        });

        if (replicated)
            body.Should().ContainEquivalentOf("\"replicatedFromPeer\":true");
        else
            body.Should().NotContainEquivalentOf("replicatedFromPeer");
    }

    [Fact]
    public async Task ReadDocketAsync_ReadsTheProposerSignature()
    {
        var header = new DocketHeader
        {
            Id = 4, RegisterId = "r", Hash = new string('e', 64), ProposerSignature = Proposer,
        };
        var client = Client(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                JsonSerializer.Serialize(header, new JsonSerializerOptions(JsonSerializerDefaults.Web)),
                System.Text.Encoding.UTF8, "application/json"),
        }));

        var docket = await client.ReadDocketAsync("r", 4);

        docket!.ProposerSignature.Should().BeEquivalentTo(Proposer);
    }

    private static DocketModel Docket(LedgerSignature? proposer) => new()
    {
        DocketId = "d",
        RegisterId = "r",
        DocketNumber = 4,
        DocketHash = new string('e', 64),
        CreatedAt = DateTimeOffset.UtcNow,
        Transactions = [],
        ProposerValidatorId = "v",
        MerkleRoot = new string('f', 64),
        ProposerSignature = proposer,
    };

    private static RegisterServiceClient Client(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond)
    {
        var serviceAuth = new Mock<IServiceAuthClient>();
        serviceAuth.Setup(a => a.GetTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("t");

        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>("SendAsync", ItExpr.IsAny<HttpRequestMessage>(), ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((req, _) => respond(req));

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceClients:RegisterService:Address"] = "http://localhost:5290",
            })
            .Build();

        return new RegisterServiceClient(
            new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost:5290/") },
            serviceAuth.Object, config, Mock.Of<ILogger<RegisterServiceClient>>());
    }
}
