// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Text;
using System.Text.Json;

using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Moq;
using Moq.Protected;

using Sorcha.Serialization;
using Sorcha.ServiceClients.Auth;
using Sorcha.ServiceClients.Participant;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Wallet.Contracts.Models;

using Xunit;

namespace Sorcha.ServiceClients.Tests.Wallet;

/// <summary>
/// SEC-016 F4: the sign response reports the algorithm, and the client never substitutes ED25519.
/// The response is serialised from the canonical <see cref="SignTransactionResponse"/> the Wallet
/// Service returns, so a drift between the two shapes fails here.
/// </summary>
public class WalletServiceClientSignAlgorithmTests
{
    private const string Address = "ws11qsigner";

    [Theory]
    [InlineData("ED25519")]
    [InlineData("ML-DSA-65")]
    [InlineData("NISTP256")]
    public async Task SignTransactionAsync_ResponseCarriesAlgorithm_ReturnsItUnchanged(string algorithm)
    {
        var client = BuildWalletClient(_ => Respond(HttpStatusCode.OK, SignResponseJson(algorithm)));

        var result = await client.SignTransactionAsync(Address, [1, 2, 3], "sorcha:docket-signing", isPreHashed: true);

        result.Algorithm.Should().Be(algorithm, "the label must be the signer's, not a guess");
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public async Task SignTransactionAsync_AlgorithmAbsent_ThrowsInvalidOperation(string? algorithm)
    {
        var client = BuildWalletClient(_ => Respond(HttpStatusCode.OK, SignResponseJson(algorithm)));

        var act = () => client.SignTransactionAsync(Address, [1, 2, 3]);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*did not include the signing algorithm*",
                "an absent algorithm used to be labelled ED25519, mislabelling every other key");
    }

    [Fact]
    public async Task SignTransactionAsync_PreSec016ResponseWithoutTheField_Throws()
    {
        // The exact body an older Wallet Service sends: no "algorithm" property at all.
        const string legacyBody =
            """{"signature":"AQID","signedBy":"ws11qsigner","signedAt":"2026-12-31T00:00:00Z","publicKey":"BAUG"}""";
        var client = BuildWalletClient(_ => Respond(HttpStatusCode.OK, legacyBody));

        var act = () => client.SignTransactionAsync(Address, [1, 2, 3]);

        await act.Should().ThrowAsync<InvalidOperationException>();
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    public async Task AutoLinkWalletAsync_AlgorithmAbsent_ThrowsWithoutCallingTenant(string? algorithm)
    {
        var called = false;
        var client = BuildParticipantClient(_ =>
        {
            called = true;
            return Respond(HttpStatusCode.OK, "{}");
        });

        var act = () => client.AutoLinkWalletAsync(Address, Guid.NewGuid(), Guid.NewGuid(), null, algorithm);

        await act.Should().ThrowAsync<ArgumentException>(
            "the wallet's algorithm labels an existing key; there is no default to apply");
        called.Should().BeFalse("the request must not be sent with a guessed algorithm");
    }

    [Fact]
    public async Task AutoLinkWalletAsync_AlgorithmGiven_SendsItUnchanged()
    {
        string? sentBody = null;
        var client = BuildParticipantClient(req =>
        {
            sentBody = req.Content!.ReadAsStringAsync().GetAwaiter().GetResult();
            return Respond(HttpStatusCode.OK, "{}");
        });

        await client.AutoLinkWalletAsync(Address, Guid.NewGuid(), Guid.NewGuid(), null, "ML-DSA-65");

        using var doc = JsonDocument.Parse(sentBody!);
        doc.RootElement.GetProperty("algorithm").GetString().Should().Be("ML-DSA-65");
    }

    // Raw wire body, not the contract type: SignTransactionResponse's initialiser refuses a null or
    // blank Algorithm, so it cannot produce the malformed bodies these tests feed the client.
    private static string SignResponseJson(string? algorithm) =>
        JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["signature"] = Convert.ToBase64String([1, 2, 3]),
            ["signedBy"] = Address,
            ["signedAt"] = DateTime.UtcNow,
            ["publicKey"] = Convert.ToBase64String([4, 5, 6]),
            ["algorithm"] = algorithm,
        }, SorchaJson.Options);

    private static HttpResponseMessage Respond(HttpStatusCode status, string body) =>
        new(status) { Content = new StringContent(body, Encoding.UTF8, "application/json") };

    private static HttpClient BuildHttp(Func<HttpRequestMessage, HttpResponseMessage> respond)
    {
        var handler = new Mock<HttpMessageHandler>();
        handler.Protected()
            .Setup<Task<HttpResponseMessage>>(
                "SendAsync",
                ItExpr.IsAny<HttpRequestMessage>(),
                ItExpr.IsAny<CancellationToken>())
            .Returns<HttpRequestMessage, CancellationToken>((req, _) => Task.FromResult(respond(req)));
        return new HttpClient(handler.Object) { BaseAddress = new Uri("http://localhost:5001") };
    }

    private static IConfiguration Config() =>
        new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ServiceClients:WalletService:Address"] = "http://localhost:5001",
                ["ServiceClients:TenantService:Address"] = "http://localhost:5450",
            })
            .Build();

    private static IServiceAuthClient Auth()
    {
        var auth = new Mock<IServiceAuthClient>();
        auth.Setup(a => a.GetTokenAsync(It.IsAny<CancellationToken>())).ReturnsAsync("test-token");
        return auth.Object;
    }

    private static WalletServiceClient BuildWalletClient(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(BuildHttp(respond), Auth(), Config(), Mock.Of<ILogger<WalletServiceClient>>());

    private static ParticipantServiceClient BuildParticipantClient(Func<HttpRequestMessage, HttpResponseMessage> respond) =>
        new(BuildHttp(respond), Auth(), Config(), Mock.Of<ILogger<ParticipantServiceClient>>());
}
