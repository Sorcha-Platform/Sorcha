// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Sorcha.Register.Core.Storage;
using Sorcha.Register.Models;
using Sorcha.Register.Models.Enums;
using Sorcha.Register.Service.Tests.Helpers;
using Sorcha.ServiceClients.Register;
using Xunit;

namespace Sorcha.Register.Service.Tests;

/// <summary>
/// SEC-016 PR 9, the PR 8a finding-H shape for the wrap policy: the REAL <see cref="RegisterServiceClient"/>
/// (the one the Blueprint Service's sender uses) reads <c>allowClassicalKeyWrap</c> from the REAL
/// <c>GET /api/registers/{id}/crypto-policy</c>, backed by a sealed control transaction in register storage.
/// </summary>
public class CryptoPolicyWireTests : IClassFixture<RegisterServiceWebApplicationFactory>
{
    private readonly RegisterServiceWebApplicationFactory _factory;

    public CryptoPolicyWireTests(RegisterServiceWebApplicationFactory factory) => _factory = factory;

    private RegisterServiceClient Client() => new(
        _factory.CreateClient(), new NoServiceAuth(),
        new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [Sorcha.ServiceClients.Configuration.SorchaServiceAddresses.CanonicalKey(
                Sorcha.ServiceClients.Configuration.SorchaService.Register)] = "http://localhost"
        }).Build(),
        NullLogger<RegisterServiceClient>.Instance);

    private sealed class NoServiceAuth : Sorcha.ServiceClients.Auth.IServiceAuthClient
    {
        public bool HasNoCredentialsConfigured => true; // keep the test client's own bearer
        public Task<string?> GetTokenAsync(CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task TheSendersClient_ReadsAllowClassicalKeyWrap_FromTheRealEndpoint(bool optIn)
    {
        var registerId = Guid.NewGuid().ToString("N");
        var repository = _factory.Services.GetRequiredService<IRegisterRepository>();
        var record = new RegisterControlRecord
        {
            RegisterId = registerId,
            Name = "Policy wire",
            CreatedAt = DateTimeOffset.UtcNow,
            Attestations = [],
            CryptoPolicy = new CryptoPolicy
            {
                Version = 1,
                AcceptedSignatureAlgorithms = ["ED25519"],
                AcceptedEncryptionSchemes = ["ML-KEM-768"],
                AcceptedHashFunctions = ["SHA-256"],
                AllowClassicalKeyWrap = optIn
            }
        };
        await repository.InsertTransactionAsync(new TransactionModel
        {
            TxId = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N"),
            RegisterId = registerId,
            SenderWallet = "system",
            Signature = "test",
            PayloadCount = 1,
            TimeStamp = DateTime.UtcNow,
            Payloads = [new PayloadModel
            {
                Data = Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record))),
                Hash = "test",
                WalletAccess = []
            }],
            MetaData = new TransactionMetaData { RegisterId = registerId, TransactionType = TransactionType.Control }
        });

        var policy = await Client().GetCryptoPolicyAsync(registerId);

        policy.Should().NotBeNull("the endpoint answers and the client reads it");
        policy!.AcceptedEncryptionSchemes.Should().Equal(new[] { "ML-KEM-768" }, "the policy is the sealed one, not the default");
        policy.AllowClassicalKeyWrap.Should().Be(optIn);
    }
}
