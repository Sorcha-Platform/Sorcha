// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Sorcha.UI.Core.Models.Credentials;
using Sorcha.UI.Core.Services.Credentials;
using Sorcha.UI.Core.Services.HolderKeys;
using Sorcha.UI.Core.Services.User.Presentation;
using Xunit;

namespace Sorcha.UI.Core.Tests.Services.Presentation;

public class SorchaWalletLocalPresenterProbeTests
{
    private const string Vct = "https://sorcha.dev/vc/assured-identity/v1";

    /// <summary>
    /// Unsigned request-object JWT with the payload fields the real endpoint serves. The
    /// <c>dcql_query</c> mirrors the exact wire shape <c>DcqlRequestBuilder.BuildCredentialQuery</c>
    /// produces for a required+optional ask (claim ids assigned only once an optional claim
    /// exists; claim_sets = [everything, required-only-floor]) — not a hand-written guess, since
    /// <see cref="Sorcha.Verifier.Engine.Dcql.DcqlCredentialQuery.Validate"/> rejects claim_sets
    /// entries that reference an id no claim declares.
    /// </summary>
    private static string BuildRequestObjectJwt(
        string? nonce = "n-123", string clientId = "did:sorcha:org:ws1qabc",
        string responseUri = "https://unit.test/api/presentations/callbacks/sorcha-wallet/rid-1",
        string state = "rid-1")
    {
        var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"oauth-authz-req+jwt"}"""));
        var payload = new Dictionary<string, object?>
        {
            ["client_id"] = clientId,
            ["response_uri"] = responseUri,
            ["nonce"] = nonce,
            ["state"] = state,
            ["response_mode"] = "direct_post",
            ["dcql_query"] = JsonDocument.Parse($$"""
                {"credentials":[{"id":"credential","format":"dc+sd-jwt",
                  "meta":{"vct_values":["{{Vct}}"]},
                  "claims":[{"id":"c0","path":["givenName"]},{"id":"c1","path":["familyName"]},{"id":"c2","path":["portrait"]}],
                  "claim_sets":[["c0","c1","c2"],["c0","c1"]]}]}
                """).RootElement,
        };
        var payloadSeg = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        return $"{header}.{payloadSeg}.";
    }

    private static (SorchaWalletLocalPresenter Presenter, CapturingHandler Http,
        Mock<IHolderKeyClient> Keys, Mock<ICredentialApiService> Creds)
        Build(string requestObjectJwt, string baseAddress = "https://unit.test/",
            string holderJwk = """{"kty":"OKP","crv":"Ed25519","x":"abc"}""", string deliveryAlgorithm = "ED25519")
    {
        var handler = new CapturingHandler(req =>
            req.RequestUri!.PathAndQuery.Contains("/request-object")
                ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(requestObjectJwt) }
                : new HttpResponseMessage(HttpStatusCode.NotFound));
        var http = new HttpClient(handler) { BaseAddress = new Uri(baseAddress) };
        var keys = new Mock<IHolderKeyClient>();
        keys.Setup(k => k.GetHolderKeysAsync(It.IsAny<CancellationToken>()))
            .ReturnsAsync(new HolderKeysView
            {
                HolderJwk = JsonDocument.Parse(holderJwk).RootElement,
                Algorithm = deliveryAlgorithm,
                WalletAddress = "ws1qcitizen",
                EncryptionPublicKey = "pk",
            });
        var creds = new Mock<ICredentialApiService>();
        creds.Setup(c => c.MatchCredentialsAsync("ws1qcitizen",
                It.IsAny<List<Sorcha.Blueprint.Models.Credentials.CredentialRequirement>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CredentialMatchResult
                { RequirementType = Vct, Matched = true, CredentialId = "urn:uuid:c1", IssuerDid = "did:sorcha:org:ws1qabc" }]);
        var presenter = new SorchaWalletLocalPresenter(
            http, keys.Object, creds.Object, TimeProvider.System,
            NullLogger<SorchaWalletLocalPresenter>.Instance);
        return (presenter, handler, keys, creds);
    }

    private static string DeepLink(string requestUri = "https://unit.test/api/presentations/rid-1/request-object")
        => $"openid4vp://authorize?request_uri={Uri.EscapeDataString(requestUri)}";

    [Fact]
    public async Task ProbeAsync_MatchingCredential_ReturnsCandidateWithRequestObjectFields()
    {
        var (presenter, _, _, _) = Build(BuildRequestObjectJwt());
        var candidate = await presenter.ProbeAsync(DeepLink());
        candidate.Should().NotBeNull();
        candidate!.Vct.Should().Be(Vct);
        candidate.Nonce.Should().Be("n-123");
        candidate.ClientId.Should().Be("did:sorcha:org:ws1qabc");
        candidate.ResponseUri.Should().Be("/api/presentations/callbacks/sorcha-wallet/rid-1"); // relative
        candidate.QueryId.Should().Be("credential");
        candidate.RequestState.Should().Be("rid-1");
        candidate.RequiredClaims.Should().BeEquivalentTo(["givenName", "familyName"]);
        candidate.OptionalClaims.Should().BeEquivalentTo(["portrait"]);
        candidate.JoseAlgorithm.Should().Be("EdDSA");
        candidate.WalletAddress.Should().Be("ws1qcitizen");
        candidate.CredentialId.Should().Be("urn:uuid:c1");
    }

    [Theory]
    [InlineData("""{"kty":"OKP","crv":"Ed25519","x":"abc"}""", "EdDSA")]
    [InlineData("""{"kty":"EC","crv":"P-256","x":"abc","y":"def"}""", "ES256")]
    public async Task ProbeAsync_TheJoseAlgorithmIsTheHolderKeys_NotTheDeliveryKeys(string holderJwk, string expected)
    {
        // SEC-016 PR 9: holder-keys now answers the ML-KEM-768 envelope key as the DELIVERY key. The
        // KB-JWT is signed by the holder key, so its alg must come from the holder JWK. Mapping the
        // delivery algorithm (as before) would refuse every local presentation from such a wallet.
        var (presenter, _, _, _) = Build(BuildRequestObjectJwt(), holderJwk: holderJwk, deliveryAlgorithm: "ML-KEM-768");

        var candidate = await presenter.ProbeAsync(DeepLink());

        candidate.Should().NotBeNull();
        candidate!.JoseAlgorithm.Should().Be(expected);
    }

    [Theory]
    [InlineData("""{"kty":1,"crv":"Ed25519","x":"abc"}""")]
    [InlineData("""{"kty":"OKP","crv":null,"x":"abc"}""")]
    [InlineData("""{"kty":"OKP","x":"abc"}""")]
    public void ToJoseAlgorithm_AMalformedHolderJwk_IsNull_RatherThanThrowing(string holderJwk)
    {
        // Direct, because ProbeAsync swallows exceptions (which would hide a throw here).
        var act = () => SorchaWalletLocalPresenter.ToJoseAlgorithm(JsonDocument.Parse(holderJwk).RootElement);

        act.Should().NotThrow().Which.Should().BeNull();
    }

    [Fact]
    public async Task ProbeAsync_CrossOriginRequestUri_ReturnsNullWithoutFetching()
    {
        var (presenter, http, _, _) = Build(BuildRequestObjectJwt());
        var candidate = await presenter.ProbeAsync(DeepLink("https://evil.example/api/presentations/x/request-object"));
        candidate.Should().BeNull();
        http.Requests.Should().BeEmpty("a cross-origin request_uri must not be fetched at all");
    }

    [Fact]
    public async Task ProbeAsync_CrossOriginResponseUri_ReturnsNull()
    {
        var jwt = BuildRequestObjectJwt(responseUri: "https://evil.example/collect");
        var (presenter, _, _, _) = Build(jwt);
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull(
            "the bearer-carrying direct_post must never target a foreign origin");
    }

    [Fact]
    public async Task ProbeAsync_NoMatchingCredential_ReturnsNull()
    {
        var (presenter, _, _, creds) = Build(BuildRequestObjectJwt());
        creds.Setup(c => c.MatchCredentialsAsync(It.IsAny<string>(),
                It.IsAny<List<Sorcha.Blueprint.Models.Credentials.CredentialRequirement>>(),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync([new CredentialMatchResult { RequirementType = Vct, Matched = false }]);
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull();
    }

    [Fact]
    public async Task ProbeAsync_HolderKeysUnavailable_ReturnsNull()
    {
        var (presenter, _, keys, _) = Build(BuildRequestObjectJwt());
        keys.Setup(k => k.GetHolderKeysAsync(It.IsAny<CancellationToken>())).ReturnsAsync((HolderKeysView?)null);
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull();
    }

    [Fact]
    public async Task ProbeAsync_MatchThrows_ReturnsNull()
    {
        // #1324: MatchCredentialsAsync throws on transport failure. The probe swallows it —
        // a probe failure degrades to the QR route, never to a dead end.
        var (presenter, _, _, creds) = Build(BuildRequestObjectJwt());
        creds.Setup(c => c.MatchCredentialsAsync(It.IsAny<string>(),
                It.IsAny<List<Sorcha.Blueprint.Models.Credentials.CredentialRequirement>>(),
                It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("boom"));
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull();
    }

    [Fact]
    public async Task ProbeAsync_MissingNonce_ReturnsNull()
    {
        var (presenter, _, _, _) = Build(BuildRequestObjectJwt(nonce: null));
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull();
    }

    /// <summary>
    /// #1330 finding 2 — a two-requirement SorchaWallet action emits a two-credential DCQL
    /// query. Local consent only ever satisfies ONE credential per share, so presenting a single
    /// candidate against a multi-credential ask would silently leave the second requirement
    /// unverified (the very failure #1311 closed loudly on the QR path). The probe must decline
    /// the local route entirely and degrade to QR, not just pick <c>Credentials[0]</c>.
    /// </summary>
    [Fact]
    public async Task ProbeAsync_MultiCredentialQuery_ReturnsNull()
    {
        var header = Base64Url.EncodeToString(Encoding.UTF8.GetBytes("""{"alg":"none","typ":"oauth-authz-req+jwt"}"""));
        var payload = new Dictionary<string, object?>
        {
            ["client_id"] = "did:sorcha:org:ws1qabc",
            ["response_uri"] = "https://unit.test/api/presentations/callbacks/sorcha-wallet/rid-1",
            ["nonce"] = "n-123",
            ["state"] = "rid-1",
            ["response_mode"] = "direct_post",
            ["dcql_query"] = JsonDocument.Parse($$"""
                {"credentials":[
                    {"id":"credential","format":"dc+sd-jwt","meta":{"vct_values":["{{Vct}}"]},
                      "claims":[{"id":"c0","path":["givenName"]}]},
                    {"id":"credential2","format":"dc+sd-jwt","meta":{"vct_values":["https://sorcha.dev/vc/other/v1"]},
                      "claims":[{"id":"c1","path":["licenceNumber"]}]}
                  ]}
                """).RootElement,
        };
        var payloadSeg = Base64Url.EncodeToString(JsonSerializer.SerializeToUtf8Bytes(payload));
        var jwt = $"{header}.{payloadSeg}.";

        var (presenter, _, _, _) = Build(jwt);
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull(
            "multi-credential local consent is out of scope — degrade to the QR route, which fails loudly by design (#1311)");
    }

    /// <summary>
    /// #1330 live-gate regression (found on n1, 2026-07-29) — THE SHIPPED SHAPE.
    /// <c>PresentationLifecycleOptions.PublicBaseUrl</c> is unset on every deployment
    /// (rehearse.ps1:402 documents this), so the lifecycle emits request_uri and response_uri as
    /// RELATIVE rooted paths. <c>Uri.TryCreate("/api/…", UriKind.Absolute)</c> SUCCEEDS as a
    /// file:// URI with an empty Authority, so the original guard misclassified the shipped shape
    /// as cross-origin and silently killed the local route — the QR-only fallback rendered on
    /// every real gate while all tests (absolute-URL fixtures only) stayed green.
    /// </summary>
    [Fact]
    public async Task ProbeAsync_RelativeRequestAndResponseUris_ReturnsCandidate()
    {
        var jwt = BuildRequestObjectJwt(
            responseUri: "/api/presentations/callbacks/sorcha-wallet/rid-1");
        var (presenter, http, _, _) = Build(jwt, baseAddress: "https://unit.test/app/");

        var candidate = await presenter.ProbeAsync(
            DeepLink("/api/presentations/rid1hex/request-object"));

        candidate.Should().NotBeNull("the shipped PublicBaseUrl-unset shape is relative and same-origin by construction");
        candidate!.ResponseUri.Should().Be("/api/presentations/callbacks/sorcha-wallet/rid-1");
        // A rooted path must resolve against the ORIGIN, not the /app/ base path.
        http.Requests[0].RequestUri.Should().Be(new Uri("https://unit.test/api/presentations/rid1hex/request-object"));
    }

    /// <summary>
    /// A protocol-relative value ("//host/…") is NOT a rooted same-origin path — resolved against
    /// an https base it becomes https://host/…, and this client attaches the citizen's bearer to
    /// every call. Must be refused before any fetch.
    /// </summary>
    [Fact]
    public async Task ProbeAsync_ProtocolRelativeRequestUri_RefusedWithoutFetching()
    {
        var (presenter, http, _, _) = Build(BuildRequestObjectJwt());
        (await presenter.ProbeAsync(DeepLink("//evil.example/api/presentations/x/request-object"))).Should().BeNull();
        http.Requests.Should().BeEmpty("a protocol-relative request_uri must never be fetched");
    }

    [Fact]
    public async Task ProbeAsync_ProtocolRelativeResponseUri_ReturnsNull()
    {
        var jwt = BuildRequestObjectJwt(responseUri: "//evil.example/collect");
        var (presenter, _, _, _) = Build(jwt);
        (await presenter.ProbeAsync(DeepLink())).Should().BeNull(
            "a protocol-relative response_uri would direct_post the bearer to a foreign origin");
    }

    [Fact]
    public async Task ProbeAsync_BackslashRequestUri_RefusedWithoutFetching()
    {
        // Backslashes normalise unpredictably during URI combination — refuse outright.
        var (presenter, http, _, _) = Build(BuildRequestObjectJwt());
        (await presenter.ProbeAsync(DeepLink(@"/\evil.example/x"))).Should().BeNull();
        http.Requests.Should().BeEmpty();
    }
}

/// <summary>Records every request and answers via the supplied responder.</summary>
internal sealed class CapturingHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
    : HttpMessageHandler
{
    public List<HttpRequestMessage> Requests { get; } = [];
    public List<string> RequestBodies { get; } = [];

    protected override async Task<HttpResponseMessage> SendAsync(
        HttpRequestMessage request, CancellationToken ct)
    {
        Requests.Add(request);
        RequestBodies.Add(request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct));
        return responder(request);
    }
}
