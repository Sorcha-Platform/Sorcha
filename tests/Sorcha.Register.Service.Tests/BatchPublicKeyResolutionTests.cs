// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using Sorcha.Register.Service.Services;
using Sorcha.Register.Service.Tests.Helpers;
using Sorcha.ServiceClients.Register.Models;
using Xunit;

namespace Sorcha.Register.Service.Tests;

/// <summary>
/// Integration tests for the batch public key resolution endpoint (T011).
/// Tests the POST /api/registers/{registerId}/participants/resolve-public-keys endpoint.
/// </summary>
[Collection("RegisterWebApp")]
public class BatchPublicKeyResolutionTests : IClassFixture<RegisterServiceWebApplicationFactory>
{
    private readonly RegisterServiceWebApplicationFactory _factory;
    private readonly HttpClient _client;
    private readonly string _registerId = "test-register-batch";

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    // SEC-016 PR 8 review (B): the resolver answers only with a key that encodes or hashes to the wallet
    // address, so the seeds are REAL address/key pairs (P-256 for "-p256" names, Ed25519 otherwise).
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (string Address, string Key)> Pairs = new();

    private static (string Address, string Key) Pair(string name) => Pairs.GetOrAdd(name, n =>
    {
        var network = n.EndsWith("p256", StringComparison.Ordinal)
            ? Sorcha.Cryptography.Enums.WalletNetworks.NISTP256
            : Sorcha.Cryptography.Enums.WalletNetworks.ED25519;
        var keys = new Sorcha.Cryptography.Core.CryptoModule().GenerateKeySetAsync(network).GetAwaiter().GetResult().Value;
        return (new Sorcha.Cryptography.Utilities.WalletUtilities().PublicKeyToWallet(keys.PublicKey.Key!, (byte)network)!,
            Convert.ToBase64String(keys.PublicKey.Key!));
    });

    private static string A(string name) => Pair(name).Address;
    private static string K(string name) => Pair(name).Key;

    [Fact]
    public async Task ResolvePublicKeysBatch_V1RecordWhoseKeyIsNotItsAddresses_IsNotFound()
    {
        // Review finding B: a record naming this address with another wallet's key is never answered.
        const string registerId = "test-register-batch-v1-forged";
        var victim = A("victim-ed");
        var payload = CreatePayloadElement("forged-v1", "Forged", "Acme Corp", "Active", 1,
            (victim, K("attacker-ed"), "ED25519", true));
        _factory.Services.GetRequiredService<ParticipantIndexService>()
            .IndexParticipant(registerId, "tx-forged-v1", payload, DateTimeOffset.UtcNow);

        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{registerId}/participants/resolve-public-keys",
            new BatchPublicKeyRequest { WalletAddresses = [victim] }, JsonOptions);

        var result = (await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions))!;
        result.Resolved.Should().BeEmpty();
        result.NotFound.Should().Equal(victim);
    }

    public BatchPublicKeyResolutionTests(RegisterServiceWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();

        // Seed the ParticipantIndexService with test data
        SeedParticipants();
    }

    private void SeedParticipants()
    {
        var index = _factory.Services.GetRequiredService<ParticipantIndexService>();

        // Active participant with ED25519 primary + P-256 secondary
        var alicePayload = CreatePayloadElement("alice-001", "Alice", "Acme Corp", "Active", 1,
            (A("alice-ed"), K("alice-ed"), "ED25519", true),
            (A("alice-p256"), K("alice-p256"), "P-256", false));
        index.IndexParticipant(_registerId, "tx-alice-1", alicePayload, DateTimeOffset.UtcNow);

        // Active participant with single address
        var bobPayload = CreatePayloadElement("bob-002", "Bob", "Acme Corp", "Active", 1,
            (A("bob-ed"), K("bob-ed"), "ED25519", true));
        index.IndexParticipant(_registerId, "tx-bob-1", bobPayload, DateTimeOffset.UtcNow);

        // Revoked participant
        var charliePayload = CreatePayloadElement("charlie-003", "Charlie", "Acme Corp", "Revoked", 2,
            (A("charlie"), K("charlie"), "ED25519", true));
        index.IndexParticipant(_registerId, "tx-charlie-1", charliePayload, DateTimeOffset.UtcNow);

        // Active participant with only P-256 key
        var dianaPayload = CreatePayloadElement("diana-004", "Diana", "Acme Corp", "Active", 1,
            (A("diana-p256"), K("diana-p256"), "P-256", true));
        index.IndexParticipant(_registerId, "tx-diana-1", dianaPayload, DateTimeOffset.UtcNow);
    }

    #region Success Cases

    [Fact]
    public async Task ResolvePublicKeysBatch_FoundAddresses_ReturnsInResolvedDict()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("alice-ed"), A("bob-ed")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().HaveCount(2);
        result.Resolved.Should().ContainKey(A("alice-ed"));
        result.Resolved.Should().ContainKey(A("bob-ed"));

        result.Resolved[A("alice-ed")].ParticipantId.Should().Be("alice-001");
        result.Resolved[A("alice-ed")].PublicKey.Should().Be(K("alice-ed"));
        result.Resolved[A("alice-ed")].Algorithm.Should().Be("ED25519");
        result.Resolved[A("alice-ed")].Status.Should().Be("Active");

        result.Resolved[A("bob-ed")].ParticipantId.Should().Be("bob-002");
        result.Resolved[A("bob-ed")].PublicKey.Should().Be(K("bob-ed"));

        result.NotFound.Should().BeEmpty();
        result.Revoked.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_NotFoundAddresses_ReturnsInNotFoundArray()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = ["nonexistent-addr-1", "nonexistent-addr-2"]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().BeEmpty();
        result.NotFound.Should().HaveCount(2);
        result.NotFound.Should().Contain("nonexistent-addr-1");
        result.NotFound.Should().Contain("nonexistent-addr-2");
        result.Revoked.Should().BeEmpty();
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_RevokedAddresses_ReturnsInRevokedArray()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("charlie")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().BeEmpty();
        result.NotFound.Should().BeEmpty();
        result.Revoked.Should().HaveCount(1);
        result.Revoked.Should().Contain(A("charlie"));
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_MixedResults_CategorisesCorrectly()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("alice-ed"), "nonexistent-addr", A("charlie"), A("bob-ed")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();

        result!.Resolved.Should().HaveCount(2);
        result.Resolved.Should().ContainKey(A("alice-ed"));
        result.Resolved.Should().ContainKey(A("bob-ed"));

        result.NotFound.Should().HaveCount(1);
        result.NotFound.Should().Contain("nonexistent-addr");

        result.Revoked.Should().HaveCount(1);
        result.Revoked.Should().Contain(A("charlie"));
    }

    #endregion

    #region Validation Cases

    [Fact]
    public async Task ResolvePublicKeysBatch_EmptyAddresses_Returns400BadRequest()
    {
        // Arrange
        var request = new { walletAddresses = Array.Empty<string>() };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_MoreThan200Addresses_Returns400BadRequest()
    {
        // Arrange
        var addresses = Enumerable.Range(1, 201).Select(i => $"addr-{i}").ToArray();
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = addresses
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Deduplication

    [Fact]
    public async Task ResolvePublicKeysBatch_DuplicateAddresses_DeduplicatedAndResolvedOnce()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("alice-ed"), A("alice-ed"), A("alice-ed")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().HaveCount(1);
        result.Resolved.Should().ContainKey(A("alice-ed"));
        result.NotFound.Should().BeEmpty();
        result.Revoked.Should().BeEmpty();
    }

    #endregion

    #region Algorithm Filter

    [Fact]
    public async Task ResolvePublicKeysBatch_WithAlgorithmFilter_ReturnsOnlyMatchingAlgorithm()
    {
        // Arrange — Alice has both ED25519 (primary) and P-256 addresses
        // Request addr-alice-p256 (a P-256 address) but filter for P-256 algorithm
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("alice-p256")],
            Algorithm = "P-256"
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().HaveCount(1);
        result.Resolved[A("alice-p256")].Algorithm.Should().Be("P-256");
        result.Resolved[A("alice-p256")].PublicKey.Should().Be(K("alice-p256"));
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_AlgorithmFilterNoMatch_ReturnsInNotFound()
    {
        // Arrange — Diana only has P-256 key; request with ED25519 filter
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("diana-p256")],
            Algorithm = "ED25519"
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().BeEmpty();
        result.NotFound.Should().Contain(A("diana-p256"));
    }

    #endregion

    #region Edge Cases

    [Fact]
    public async Task ResolvePublicKeysBatch_SingleAddress_Works()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("bob-ed")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{_registerId}/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().HaveCount(1);
        result.Resolved[A("bob-ed")].ParticipantName.Should().Be("Bob");
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_NonExistentRegister_ReturnsAllNotFound()
    {
        // Arrange
        var request = new BatchPublicKeyRequest
        {
            WalletAddresses = [A("alice-ed")]
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            "/api/registers/nonexistent-register/participants/resolve-public-keys",
            request,
            JsonOptions);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(JsonOptions);
        result.Should().NotBeNull();
        result!.Resolved.Should().BeEmpty();
        result.NotFound.Should().Contain(A("alice-ed"));
    }

    #endregion

    #region Helper Methods

    // ── SEC-016 PR 8b: v2 records answer with the BOUND encryption key, over real HTTP ─────────────

    private static async Task<(string Address, string SigningKey, string Kem, string Binding)> NewBoundWalletAsync(string kemOverride = "")
    {
        var crypto = new Sorcha.Cryptography.Core.CryptoModule();
        var signing = (await crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ED25519)).Value!;
        var kem = (await crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ML_KEM_768)).Value!;
        var address = new Sorcha.Cryptography.Utilities.WalletUtilities()
            .PublicKeyToWallet(signing.PublicKey.Key!, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ED25519)!;
        var binding = Sorcha.Cryptography.Utilities.EncryptionKeyBinding.Sign(
            address, "ED25519", signing.PrivateKey.Key!, "ML-KEM-768", 1, kem.PublicKey.Key!);
        return (address, Convert.ToBase64String(signing.PublicKey.Key!),
            kemOverride.Length > 0 ? kemOverride : Convert.ToBase64String(kem.PublicKey.Key!),
            Convert.ToBase64String(binding));
    }

    private void SeedV2(string registerId, string participantId, (string Address, string SigningKey, string Kem, string Binding) w)
    {
        var json = $$$"""
        {"participantId":"{{{participantId}}}","organizationName":"Acme Corp","participantName":"{{{participantId}}}",
         "status":"Active","version":1,"schemaVersion":2,
         "addresses":[{"walletAddress":"{{{w.Address}}}","publicKey":"{{{w.SigningKey}}}","algorithm":"ED25519","primary":true,
           "encryption":{"algorithm":"ML-KEM-768","publicKey":"{{{w.Kem}}}","keyVersion":1,"binding":"{{{w.Binding}}}"}}]}
        """;
        _factory.Services.GetRequiredService<ParticipantIndexService>()
            .IndexParticipant(registerId, $"tx-{participantId}", JsonSerializer.Deserialize<JsonElement>(json), DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_V2Record_ReturnsTheBoundKemKey_AndTheClientReadsEveryBindingField()
    {
        const string registerId = "test-register-batch-v2";
        var wallet = await NewBoundWalletAsync();
        SeedV2(registerId, "v2-good", wallet);

        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{registerId}/participants/resolve-public-keys",
            new BatchPublicKeyRequest { WalletAddresses = [wallet.Address] }, JsonOptions);

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        // Read exactly as RegisterServiceClient reads it.
        var result = (await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(Sorcha.Serialization.SorchaJson.Options))!;
        var key = result.Resolved[wallet.Address];
        key.Algorithm.Should().Be("ML-KEM-768");
        key.PublicKey.Should().Be(wallet.Kem);
        key.KeyVersion.Should().Be(1);
        key.Binding.Should().Be(wallet.Binding);
        key.SigningPublicKey.Should().Be(wallet.SigningKey);
        key.SigningAlgorithm.Should().Be("ED25519");
    }

    [Fact]
    public async Task ResolvePublicKeysBatch_V2RecordWithASubstitutedKemKey_IsNotFound_NeverTheSigningKey()
    {
        const string registerId = "test-register-batch-v2-forged";
        var attacker = await NewBoundWalletAsync();
        var victim = await NewBoundWalletAsync(kemOverride: attacker.Kem);
        SeedV2(registerId, "v2-forged", victim);

        var response = await _client.PostAsJsonAsync(
            $"/api/registers/{registerId}/participants/resolve-public-keys",
            new BatchPublicKeyRequest { WalletAddresses = [victim.Address] }, JsonOptions);

        var result = (await response.Content.ReadFromJsonAsync<BatchPublicKeyResponse>(Sorcha.Serialization.SorchaJson.Options))!;
        result.Resolved.Should().BeEmpty("an unbound encryption key is never handed out");
        result.NotFound.Should().Equal(victim.Address);
    }

    private static JsonElement CreatePayloadElement(
        string participantId,
        string participantName,
        string organizationName,
        string status,
        int version,
        params (string addr, string key, string algo, bool primary)[] addresses)
    {
        var addrArray = addresses.Select(a => new
        {
            walletAddress = a.addr,
            publicKey = a.key,
            algorithm = a.algo,
            primary = a.primary
        });

        var payload = new
        {
            participantId,
            participantName,
            organizationName,
            status,
            version,
            addresses = addrArray
        };

        var json = JsonSerializer.Serialize(payload, new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase
        });

        return JsonSerializer.Deserialize<JsonElement>(json);
    }

    #endregion
}
