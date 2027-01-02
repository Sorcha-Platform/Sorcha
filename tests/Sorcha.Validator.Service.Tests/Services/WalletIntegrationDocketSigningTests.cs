// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Binary;
using System.Net;
using System.Net.Http.Headers;
using FluentAssertions;
using Google.Protobuf;
using Grpc.Net.Client;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Validator.Service.Configuration;
using Sorcha.Validator.Service.Services;
using Sorcha.Wallet.Contracts.Constants;
using Sorcha.Wallet.Service.Protos;
using Xunit;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 11b: the Validator's local signing client signs dockets and votes through gRPC <c>SignData</c> with
/// the <c>sorcha:docket-signing</c> derivation context, and never asks for a private key. The requests are captured
/// off the wire (real <see cref="GrpcChannel"/>, real protobuf framing).
/// </summary>
public class WalletIntegrationDocketSigningTests
{
    [Fact]
    public async Task SignDocketAsync_UsesSignDataWithTheDocketSigningContext_AndExportsNoKey()
    {
        var handler = new CapturingGrpcHandler(new SignDataResponse
        {
            Signature = ByteString.CopyFrom(new byte[64]),
            PublicKey = ByteString.CopyFrom(new byte[] { 7, 7, 7 }),
            Algorithm = WalletAlgorithm.MlDsa65,
        });
        using var service = Service(handler);
        var digest = Enumerable.Range(0, 32).Select(i => (byte)i).ToArray();

        var signature = await service.SignDocketAsync(digest);

        handler.Paths.Should().ContainSingle().Which.Should().EndWith("/SignData");
        var request = SignDataRequest.Parser.ParseFrom(handler.Bodies.Single());
        request.DerivationPath.Should().Be(SorchaDerivationPaths.DocketSigning);
        request.DataHash.ToByteArray().Should().Equal(digest);
        request.WalletId.Should().Be("ws1-system");

        signature.PublicKey.Should().Equal(7, 7, 7);
        signature.Algorithm.Should().Be("ML-DSA-65", "the algorithm the Wallet Service reports, never a wallet-level guess");
    }

    [Fact]
    public async Task SignVoteAsync_UsesTheSameDocketSigningKey()
    {
        var handler = new CapturingGrpcHandler(new SignDataResponse
        {
            Signature = ByteString.CopyFrom(new byte[64]),
            PublicKey = ByteString.CopyFrom(new byte[] { 1 }),
            Algorithm = WalletAlgorithm.Ed25519,
        });
        using var service = Service(handler);

        await service.SignVoteAsync(new byte[32]);

        SignDataRequest.Parser.ParseFrom(handler.Bodies.Single()).DerivationPath
            .Should().Be(SorchaDerivationPaths.DocketSigning);
        handler.Paths.Should().NotContain(p => p.EndsWith("/GetDerivedKey"));
    }

    [Fact]
    public async Task UnspecifiedAlgorithmInTheResponse_IsRefused()
    {
        var handler = new CapturingGrpcHandler(new SignDataResponse
        {
            Signature = ByteString.CopyFrom(new byte[64]),
            PublicKey = ByteString.CopyFrom(new byte[] { 1 }),
            Algorithm = WalletAlgorithm.Unspecified,
        });
        using var service = Service(handler);

        await FluentActions.Invoking(() => service.SignDocketAsync(new byte[32]))
            .Should().ThrowAsync<System.Security.Cryptography.CryptographicException>();
    }

    private static WalletIntegrationService Service(HttpMessageHandler handler) => new(
        new Mock<ILogger<WalletIntegrationService>>().Object,
        new Mock<ICryptoModule>().Object,
        new WalletConfiguration { WalletId = "ws1-system", Endpoint = new Uri("http://wallet"), RetryPolicy = new RetryPolicyConfiguration { MaxRetries = 0 } },
        GrpcChannel.ForAddress("http://wallet", new GrpcChannelOptions { HttpHandler = handler }));

    /// <summary>Answers every unary gRPC call with <paramref name="response"/>, recording what was asked.</summary>
    private sealed class CapturingGrpcHandler(IMessage response) : HttpMessageHandler
    {
        public List<string> Paths { get; } = [];
        public List<byte[]> Bodies { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            var framed = await request.Content!.ReadAsByteArrayAsync(ct);
            Bodies.Add(framed[5..]); // 1 compression byte + 4 length bytes

            var payload = response.ToByteArray();
            var body = new byte[5 + payload.Length];
            BinaryPrimitives.WriteUInt32BigEndian(body.AsSpan(1, 4), (uint)payload.Length);
            payload.CopyTo(body, 5);

            var message = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Version = new Version(2, 0),
                Content = new ByteArrayContent(body),
            };
            message.Content.Headers.ContentType = new MediaTypeHeaderValue("application/grpc");
            message.TrailingHeaders.Add("grpc-status", "0");
            return message;
        }
    }
}
