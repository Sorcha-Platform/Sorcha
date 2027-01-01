using Microsoft.Extensions.DependencyInjection;
using Sorcha.Wallet.Contracts.Models;
using Sorcha.Wallet.Service.IntegrationTests.Fixtures;
using Sorcha.Wallet.Service.Models;

namespace Sorcha.Wallet.Service.IntegrationTests;

/// <summary>
/// Integration tests for Wallet Service API endpoints.
/// Uses test authentication handler to bypass JWT validation.
/// </summary>
[Collection("WalletService")]
public class WalletServiceApiTests
{
    private readonly HttpClient _client;
    private readonly WalletServiceWebApplicationFactory _factory;

    public WalletServiceApiTests(WalletServiceWebApplicationFactory factory)
    {
        _factory = factory;
        _client = _factory.CreateAuthenticatedClient();
    }

    #region Wallet CRUD Tests

    [Fact]
    public async Task CreateWallet_ShouldReturnCreatedWallet_WhenValidRequest()
    {
        // Arrange
        var request = new CreateWalletRequest
        {
            Name = "Integration Test Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/wallets", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var result = await response.Content.ReadFromJsonAsync<CreateWalletResponse>();
        result.Should().NotBeNull();
        result!.Wallet.Should().NotBeNull();
        result.Wallet.Name.Should().Be("Integration Test Wallet");
        result.Wallet.Algorithm.Should().Be("ED25519");
        result.Wallet.Address.Should().NotBeNullOrEmpty();
        result.MnemonicWords.Should().HaveCount(12);
    }

    [Fact]
    public async Task CreateWallet_With24Words_ShouldReturnCreatedWallet()
    {
        // Arrange
        var request = new CreateWalletRequest
        {
            Name = "24-Word Wallet",
            Algorithm = "ED25519",
            WordCount = 24
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/wallets", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var result = await response.Content.ReadFromJsonAsync<CreateWalletResponse>();
        result!.MnemonicWords.Should().HaveCount(24);
    }

    [Fact]
    public async Task GetWallet_ShouldReturnWallet_WhenExists()
    {
        // Arrange - First create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Test Get Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var createdWallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = createdWallet!.Wallet.Address;

        // Act
        var response = await _client.GetAsync($"/api/v1/wallets/{walletAddress}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var wallet = await response.Content.ReadFromJsonAsync<WalletDto>();
        wallet.Should().NotBeNull();
        wallet!.Address.Should().Be(walletAddress);
        wallet.Name.Should().Be("Test Get Wallet");
    }

    [Fact]
    public async Task GetWallet_ShouldReturnNotFound_WhenDoesNotExist()
    {
        // Act
        var response = await _client.GetAsync("/api/v1/wallets/ws1nonexistent");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task ListWallets_ShouldReturnAllUserWallets()
    {
        // Arrange - Create multiple wallets
        var wallet1 = new CreateWalletRequest { Name = "Wallet 1", Algorithm = "ED25519", WordCount = 12 };
        var wallet2 = new CreateWalletRequest { Name = "Wallet 2", Algorithm = "NISTP256", WordCount = 12 };

        await _client.PostAsJsonAsync("/api/v1/wallets", wallet1);
        await _client.PostAsJsonAsync("/api/v1/wallets", wallet2);

        // Act
        var response = await _client.GetAsync("/api/v1/wallets");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var wallets = await response.Content.ReadFromJsonAsync<List<WalletDto>>();
        wallets.Should().NotBeNull();
        wallets!.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task UpdateWallet_ShouldReturnUpdatedWallet()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Original Name",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var createdWallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = createdWallet!.Wallet.Address;

        var updateRequest = new UpdateWalletRequest
        {
            Name = "Updated Name",
            Tags = new Dictionary<string, string> { { "environment", "production" } }
        };

        // Act
        var response = await _client.PatchAsync(
            $"/api/v1/wallets/{walletAddress}",
            JsonContent.Create(updateRequest));

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var updatedWallet = await response.Content.ReadFromJsonAsync<WalletDto>();
        updatedWallet!.Name.Should().Be("Updated Name");
    }

    [Fact]
    public async Task DeleteWallet_ShouldReturnNoContent()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "To Be Deleted",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var createdWallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = createdWallet!.Wallet.Address;

        // Act
        var response = await _client.DeleteAsync($"/api/v1/wallets/{walletAddress}");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify it's deleted (soft delete, so it should still exist but be marked as deleted)
        var getResponse = await _client.GetAsync($"/api/v1/wallets/{walletAddress}");
        // The behavior depends on whether soft-deleted wallets are returned
    }

    #endregion

    #region Wallet Recovery Tests

    [Fact]
    public async Task RecoverWallet_ShouldReturnRecoveredWallet_WhenValidMnemonic()
    {
        // Arrange - First create a wallet to get a valid mnemonic
        var createRequest = new CreateWalletRequest
        {
            Name = "Original Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var created = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var mnemonicWords = created!.MnemonicWords;
        var originalAddress = created.Wallet.Address;

        // Delete the wallet first
        await _client.DeleteAsync($"/api/v1/wallets/{originalAddress}");

        // Act - Recover using the mnemonic
        var recoverRequest = new RecoverWalletRequest
        {
            MnemonicWords = mnemonicWords,
            Name = "Recovered Wallet",
            Algorithm = "ED25519"
        };

        var recoverResponse = await _client.PostAsJsonAsync("/api/v1/wallets/recover", recoverRequest);

        // Assert
        recoverResponse.StatusCode.Should().Be(HttpStatusCode.OK);

        var recoveredWallet = await recoverResponse.Content.ReadFromJsonAsync<WalletDto>();
        recoveredWallet.Should().NotBeNull();
        recoveredWallet!.Address.Should().Be(originalAddress); // Same mnemonic = same address
        recoveredWallet.Name.Should().Be("Recovered Wallet");
    }

    #endregion

    #region Transaction Signing Tests

    [Fact]
    public async Task SignTransaction_ShouldReturnSignature()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Signing Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var transactionData = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("test transaction data"));
        var signRequest = new SignTransactionRequest
        {
            TransactionData = transactionData
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{walletAddress}/sign",
            signRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<SignTransactionResponse>();
        result.Should().NotBeNull();
        result!.Signature.Should().NotBeNullOrEmpty();
        result.SignedBy.Should().Be(walletAddress);
        result.SignedAt.Should().BeCloseTo(DateTime.UtcNow, TimeSpan.FromMinutes(1));
    }

    /// <summary>
    /// SEC-016 F4: the sign response names the algorithm that signed, on the primary-key path and
    /// on the derivation-path (purpose key) path. Before this, the field did not exist and every
    /// caller guessed ED25519.
    /// </summary>
    [Theory]
    [InlineData("ED25519", null, "ED25519")]
    [InlineData("ED25519", "sorcha:docket-signing", "ED25519")]
    [InlineData("NISTP256", null, "NISTP256")]
    [InlineData("NISTP256", "sorcha:register-attestation", "NISTP256")]
    [InlineData("ML-DSA-65", null, "ML-DSA-65")]
    // No ML-DSA-65 derivation-path row: a derivation-path signature from an ML-DSA-65 wallet fails
    // today (500, "A BIP32 seed should be between 16 and 64 bytes"), because the legacy-leaf chain
    // feeds the 4,032-byte ML-DSA private key to BIP32. Pre-existing; SEC-016 PR 7 (research F2/F3).
    [InlineData("P-256", null, "NISTP256")] // an alias stored at create comes back canonical
    public async Task SignTransaction_ReturnsTheSigningAlgorithm(
        string walletAlgorithm, string? derivationPath, string expectedAlgorithm)
    {
        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", new CreateWalletRequest
        {
            Name = $"Algorithm {walletAlgorithm} Wallet",
            Algorithm = walletAlgorithm,
            WordCount = 12
        });
        createResponse.StatusCode.Should().Be(HttpStatusCode.Created);
        var wallet = (await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>())!.Wallet;

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{wallet.Address}/sign", new SignTransactionRequest
        {
            TransactionData = Convert.ToBase64String(new byte[32]),
            DerivationPath = derivationPath,
            IsPreHashed = true
        });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var result = await response.Content.ReadFromJsonAsync<SignTransactionResponse>();
        result!.Algorithm.Should().Be(expectedAlgorithm);
        if (derivationPath is not null)
        {
            result.PublicKey.Should().NotBe(wallet.PublicKey,
                "a derivation-path signature is made with the derived purpose key, whose algorithm is reported");
        }
    }

    /// <summary>
    /// SEC-016: a system-wallet recover without an algorithm is refused, never given the configured
    /// default. The wrong algorithm derives a different, valid key from the same phrase.
    /// </summary>
    [Theory]
    [InlineData(false, null)]   // property absent
    [InlineData(true, null)]    // explicit null
    [InlineData(true, "")]
    [InlineData(true, "ML-KEM-768")] // cannot sign
    public async Task RecoverSystemWallet_NoUsableAlgorithm_ReturnsBadRequest(bool include, string? algorithm)
    {
        const string phrase = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about";
        object body = include
            ? new { validatorId = $"v-{Guid.NewGuid():N}", mnemonic = phrase, algorithm }
            : new { validatorId = $"v-{Guid.NewGuid():N}", mnemonic = phrase };

        // CanRecoverSystemWallet admits a service-tier caller; the 400 must come from the algorithm
        // check, not from authorization.
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/wallets/system/recover")
        {
            Content = JsonContent.Create(body)
        };
        request.Headers.Add("X-Test-Token-Type", "service");
        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        if (include)
        {
            (await response.Content.ReadAsStringAsync()).Should().Contain("algorithm");
        }
    }

    [Fact]
    public async Task RecoverSystemWallet_ExplicitAlgorithm_IsCreated()
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/wallets/system/recover")
        {
            Content = JsonContent.Create(new
            {
                validatorId = $"v-{Guid.NewGuid():N}",
                mnemonic = "abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon abandon about",
                algorithm = "ED25519"
            })
        };
        request.Headers.Add("X-Test-Token-Type", "service");

        var response = await _client.SendAsync(request);

        response.StatusCode.Should().Be(HttpStatusCode.Created,
            "the same request with the algorithm named succeeds, so the 400s above come from the algorithm check");
    }

    [Fact]
    public async Task SignTransaction_ShouldReturnBadRequest_WhenInvalidBase64()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Test Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();

        var signRequest = new SignTransactionRequest
        {
            TransactionData = "not-valid-base64!!!"
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{wallet!.Wallet.Address}/sign",
            signRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Encryption/Decryption Tests

    [Fact]
    public async Task EncryptAndDecrypt_ShouldRoundTrip()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Crypto Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var originalData = "Secret message that needs encryption";
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(originalData));

        // Act - Encrypt
        var encryptRequest = new EncryptPayloadRequest { Payload = payload };
        var encryptResponse = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{walletAddress}/encrypt",
            encryptRequest);

        encryptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var encryptResult = await encryptResponse.Content.ReadFromJsonAsync<EncryptPayloadResponse>();

        // Act - Decrypt
        var decryptRequest = new DecryptPayloadRequest
        {
            EncryptedPayload = encryptResult!.EncryptedPayload
        };
        var decryptResponse = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{walletAddress}/decrypt",
            decryptRequest);

        // Assert
        decryptResponse.StatusCode.Should().Be(HttpStatusCode.OK);
        var decryptResult = await decryptResponse.Content.ReadFromJsonAsync<DecryptPayloadResponse>();

        var decryptedData = System.Text.Encoding.UTF8.GetString(
            Convert.FromBase64String(decryptResult!.DecryptedPayload));
        decryptedData.Should().Be(originalData);
    }

    // SEC-016 PR 8: the endpoint routes by the wrap's recorded algorithm.
    private async Task<(string Address, byte[] KemPublicKey)> CreateWalletWithEncryptionKeyAsync()
    {
        var create = await _client.PostAsJsonAsync("/api/v1/wallets",
            new CreateWalletRequest { Name = "PR8 wallet", Algorithm = "ED25519", WordCount = 12 });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var address = (await create.Content.ReadFromJsonAsync<CreateWalletResponse>())!.Wallet.Address;

        using var scope = _factory.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<Sorcha.Wallet.Core.Repositories.Interfaces.IWalletRepository>();
        var key = (await repository.GetEncryptionKeysAsync(address)).Should().ContainSingle(
            "a wallet created through the API must hold its slot-110 encryption key").Subject;
        return (address, Convert.FromBase64String(key.PublicKey));
    }

    [Theory]
    [InlineData("ML_KEM_768")]
    [InlineData("ML-KEM-768")]
    public async Task Decrypt_AKemWrap_WithTheRecordedAlgorithm_OpensWithTheEnvelopeKey(string recorded)
    {
        var (address, kem) = await CreateWalletWithEncryptionKeyAsync();
        var payloadKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var wrap = await new Sorcha.Cryptography.Core.CryptoModule().EncryptAsync(
            payloadKey, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ML_KEM_768, kem);

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{address}/decrypt",
            new DecryptPayloadRequest { EncryptedPayload = Convert.ToBase64String(wrap.Value!), Algorithm = recorded });

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        Convert.FromBase64String((await response.Content.ReadFromJsonAsync<DecryptPayloadResponse>())!.DecryptedPayload)
            .Should().Equal(payloadKey);
    }

    private sealed class ForwardCallerToken : Sorcha.ServiceClients.Auth.IServiceAuthClient
    {
        public bool HasNoCredentialsConfigured => true; // leave the test client's bearer in place
        public Task<string?> GetTokenAsync(System.Threading.CancellationToken cancellationToken = default) => Task.FromResult<string?>(null);

    }

    [Theory]
    [InlineData("ML_KEM_768", null)]
    [InlineData("ML_KEM_768", 1)]
    [InlineData("ML-KEM-768", null)]
    public async Task TheRealBlueprintWalletClient_UnwrapsAKemWrap_ThroughTheRealDecryptEndpoint(string recorded, int? keyVersion)
    {
        // Review finding H: the request JSON the shared client (the one the Blueprint Service's
        // StateReconstructionService uses) sends must bind to the endpoint's algorithm / keyVersion.
        var (address, kem) = await CreateWalletWithEncryptionKeyAsync();
        var payloadKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var wrap = await new Sorcha.Cryptography.Core.CryptoModule().EncryptAsync(
            payloadKey, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ML_KEM_768, kem);

        var client = new Sorcha.ServiceClients.Wallet.WalletServiceClient(
            _factory.CreateAuthenticatedClient(), new ForwardCallerToken(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Sorcha.ServiceClients.Wallet.WalletServiceClient>.Instance);

        (await client.DecryptWrappedKeyAsync(address, wrap.Value!, recorded, keyVersion, wrapVersion: null, groupId: null, delegationToken: "ignored"))
            .Should().Equal(payloadKey);

        // And the counterfactual: without the recorded algorithm the same request takes the legacy
        // path, which cannot open a KEM wrap. If the fields did not bind, the call above would fail too.
        var legacy = () => client.DecryptWrappedKeyAsync(address, wrap.Value!, wrapAlgorithm: null, keyVersion: null, wrapVersion: null, groupId: null);
        await legacy.Should().ThrowAsync<HttpRequestException>();
    }

    [Fact]
    public async Task TheRealBlueprintWalletClient_UnwrapsAV2Wrap_ThroughTheRealDecryptEndpoint()
    {
        // SEC-016 PR 9, the finding-H shape for wrap v2: the client's wrapVersion / groupId must bind to
        // the endpoint, and the route address is the recorded recipient the wrap is bound to.
        var (address, kem) = await CreateWalletWithEncryptionKeyAsync();
        var payloadKey = System.Security.Cryptography.RandomNumberGenerator.GetBytes(32);
        var groupId = new string('c', 64);
        var wrap = Sorcha.Cryptography.Core.PayloadKeyWrap.WrapV2(
            new Sorcha.Cryptography.Core.PqcEncapsulationProvider(), kem, payloadKey, groupId, address).Value!;

        var client = new Sorcha.ServiceClients.Wallet.WalletServiceClient(
            _factory.CreateAuthenticatedClient(), new ForwardCallerToken(),
            new Microsoft.Extensions.Configuration.ConfigurationBuilder().Build(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<Sorcha.ServiceClients.Wallet.WalletServiceClient>.Instance);

        (await client.DecryptWrappedKeyAsync(address, wrap, "ML_KEM_768", 1, wrapVersion: 2, groupId: groupId))
            .Should().Equal(payloadKey);

        // Counterfactuals: if wrapVersion or groupId did not bind, or the group were not authenticated,
        // one of these would succeed.
        var asV1 = () => client.DecryptWrappedKeyAsync(address, wrap, "ML_KEM_768", 1, wrapVersion: null, groupId: groupId);
        await asV1.Should().ThrowAsync<HttpRequestException>();
        var otherGroup = () => client.DecryptWrappedKeyAsync(address, wrap, "ML_KEM_768", 1, wrapVersion: 2, groupId: new string('d', 64));
        await otherGroup.Should().ThrowAsync<HttpRequestException>();
    }

    [Theory]
    [InlineData(2, null, "ML_KEM_768")]   // a v2 wrap without its group
    [InlineData(3, "g", "ML_KEM_768")]    // an unknown wrap version
    [InlineData(2, "g", "ED25519")]       // v2 under a classical algorithm
    public async Task Decrypt_AWrapItCannotClassify_IsABadRequest(int wrapVersion, string? groupId, string algorithm)
    {
        var (address, _) = await CreateWalletWithEncryptionKeyAsync();

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{address}/decrypt",
            new DecryptPayloadRequest
            {
                EncryptedPayload = Convert.ToBase64String(new byte[1160]),
                Algorithm = algorithm,
                WrapVersion = wrapVersion,
                GroupId = groupId
            });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, "a reader never guesses a wrap construction");
    }

    [Fact]
    public async Task GetEncryptionKey_ReturnsTheStoredKey_AndABindingThatVerifies()
    {
        var (address, kem) = await CreateWalletWithEncryptionKeyAsync();

        var response = await _client.GetAsync($"/api/v1/wallets/{address}/encryption-key");

        response.StatusCode.Should().Be(HttpStatusCode.OK);
        var dto = (await response.Content.ReadFromJsonAsync<WalletEncryptionKeyDto>())!;
        dto.WalletAddress.Should().Be(address);
        dto.Algorithm.Should().Be("ML-KEM-768");
        dto.KeyVersion.Should().Be(1);
        Convert.FromBase64String(dto.PublicKey).Should().Equal(kem);

        Sorcha.Cryptography.Utilities.EncryptionKeyBinding.Verify(
                dto.WalletAddress, dto.SigningAlgorithm,
                Convert.FromBase64String(dto.SigningPublicKey), dto.Algorithm, dto.KeyVersion,
                Convert.FromBase64String(dto.PublicKey), Convert.FromBase64String(dto.Binding))
            .Should().Be(Sorcha.Cryptography.Utilities.EncryptionKeyBindingResult.Valid);
    }

    [Fact]
    public async Task GetEncryptionKey_ForAStandaloneKemWallet_Is404()
    {
        var create = await _client.PostAsJsonAsync("/api/v1/wallets",
            new CreateWalletRequest { Name = "kem", Algorithm = "ML-KEM-768", WordCount = 12 });
        create.StatusCode.Should().Be(HttpStatusCode.Created);
        var address = (await create.Content.ReadFromJsonAsync<CreateWalletResponse>())!.Wallet.Address;

        (await _client.GetAsync($"/api/v1/wallets/{address}/encryption-key")).StatusCode.Should().Be(HttpStatusCode.NotFound);
    }

    [Fact]
    public async Task Decrypt_AKemWrapAtAVersionTheWalletDoesNotHold_Is409()
    {
        var (address, _) = await CreateWalletWithEncryptionKeyAsync();

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{address}/decrypt",
            new DecryptPayloadRequest { EncryptedPayload = Convert.ToBase64String(new byte[1200]), Algorithm = "ML-KEM-768", KeyVersion = 2 });

        response.StatusCode.Should().Be(HttpStatusCode.Conflict);
    }

    [Theory]
    [InlineData("ED25519", 1)]
    [InlineData(null, 1)]
    public async Task Decrypt_AKeyVersionOnANonKemWrap_Is400(string? recorded, int keyVersion)
    {
        var (address, _) = await CreateWalletWithEncryptionKeyAsync();

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{address}/decrypt",
            new DecryptPayloadRequest { EncryptedPayload = Convert.ToBase64String(new byte[80]), Algorithm = recorded, KeyVersion = keyVersion });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Theory]
    [InlineData("NISTP256")]
    [InlineData("NOT-AN-ALGORITHM")]
    public async Task Decrypt_AnUnknownOrMismatchedRecordedAlgorithm_Is400(string recorded)
    {
        var (address, _) = await CreateWalletWithEncryptionKeyAsync();

        var response = await _client.PostAsJsonAsync($"/api/v1/wallets/{address}/decrypt",
            new DecryptPayloadRequest { EncryptedPayload = Convert.ToBase64String(new byte[80]), Algorithm = recorded });

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion

    #region Access Control Tests

    [Fact]
    public async Task GrantAccess_ShouldReturnCreatedAccess()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Access Control Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var grantRequest = new GrantAccessRequest
        {
            Subject = "user-123",
            AccessRight = "ReadWrite",
            Reason = "Integration test"
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{walletAddress}/access",
            grantRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var access = await response.Content.ReadFromJsonAsync<WalletAccessDto>();
        access.Should().NotBeNull();
        access!.Subject.Should().Be("user-123");
        access.AccessRight.Should().Be("ReadWrite");
    }

    [Fact]
    public async Task GetAccess_ShouldReturnAccessList()
    {
        // Arrange - Create a wallet and grant access
        var createRequest = new CreateWalletRequest
        {
            Name = "Multi Access Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var grant1 = new GrantAccessRequest { Subject = "user-1", AccessRight = "ReadWrite" };
        var grant2 = new GrantAccessRequest { Subject = "user-2", AccessRight = "ReadOnly" };

        await _client.PostAsJsonAsync($"/api/v1/wallets/{walletAddress}/access", grant1);
        await _client.PostAsJsonAsync($"/api/v1/wallets/{walletAddress}/access", grant2);

        // Act
        var response = await _client.GetAsync($"/api/v1/wallets/{walletAddress}/access");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var accessList = await response.Content.ReadFromJsonAsync<List<WalletAccessDto>>();
        accessList.Should().NotBeNull();
        accessList!.Should().HaveCountGreaterThanOrEqualTo(2);
    }

    [Fact]
    public async Task CheckAccess_ShouldReturnTrue_WhenAccessGranted()
    {
        // Arrange - Create wallet and grant access
        var createRequest = new CreateWalletRequest
        {
            Name = "Check Access Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var grantRequest = new GrantAccessRequest
        {
            Subject = "user-999",
            AccessRight = "ReadOnly"
        };

        await _client.PostAsJsonAsync($"/api/v1/wallets/{walletAddress}/access", grantRequest);

        // Act
        var response = await _client.GetAsync(
            $"/api/v1/wallets/{walletAddress}/access/user-999/check?requiredRight=ReadOnly");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.OK);

        var result = await response.Content.ReadFromJsonAsync<AccessCheckResponse>();
        result.Should().NotBeNull();
        result!.HasAccess.Should().BeTrue();
    }

    [Fact]
    public async Task RevokeAccess_ShouldReturnNoContent()
    {
        // Arrange - Create wallet and grant access
        var createRequest = new CreateWalletRequest
        {
            Name = "Revoke Access Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();
        var walletAddress = wallet!.Wallet.Address;

        var grantRequest = new GrantAccessRequest
        {
            Subject = "user-to-revoke",
            AccessRight = "ReadWrite"
        };

        await _client.PostAsJsonAsync($"/api/v1/wallets/{walletAddress}/access", grantRequest);

        // Act
        var response = await _client.DeleteAsync(
            $"/api/v1/wallets/{walletAddress}/access/user-to-revoke");

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.NoContent);

        // Verify access is revoked
        var checkResponse = await _client.GetAsync(
            $"/api/v1/wallets/{walletAddress}/access/user-to-revoke/check?requiredRight=ReadWrite");
        var checkResult = await checkResponse.Content.ReadFromJsonAsync<AccessCheckResponse>();
        checkResult!.HasAccess.Should().BeFalse();
    }

    #endregion

    #region Multiple Algorithm Support Tests

    [Theory]
    [InlineData("ED25519")]
    [InlineData("NISTP256")]
    public async Task CreateWallet_ShouldSupportDifferentAlgorithms(string algorithm)
    {
        // Arrange
        var request = new CreateWalletRequest
        {
            Name = $"{algorithm} Wallet",
            Algorithm = algorithm,
            WordCount = 12
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/wallets", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.Created);

        var wallet = await response.Content.ReadFromJsonAsync<CreateWalletResponse>();
        wallet!.Wallet.Algorithm.Should().Be(algorithm);
    }

    #endregion

    #region Error Handling Tests

    [Fact]
    public async Task CreateWallet_ShouldReturnBadRequest_WhenInvalidAlgorithm()
    {
        // Arrange
        var request = new CreateWalletRequest
        {
            Name = "Invalid Algorithm Wallet",
            Algorithm = "INVALID_ALGORITHM",
            WordCount = 12
        };

        // Act
        var response = await _client.PostAsJsonAsync("/api/v1/wallets", request);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    [Fact]
    public async Task GrantAccess_ShouldReturnBadRequest_WhenInvalidAccessRight()
    {
        // Arrange - Create a wallet
        var createRequest = new CreateWalletRequest
        {
            Name = "Test Wallet",
            Algorithm = "ED25519",
            WordCount = 12
        };

        var createResponse = await _client.PostAsJsonAsync("/api/v1/wallets", createRequest);
        var wallet = await createResponse.Content.ReadFromJsonAsync<CreateWalletResponse>();

        var grantRequest = new GrantAccessRequest
        {
            Subject = "user-123",
            AccessRight = "InvalidRight"
        };

        // Act
        var response = await _client.PostAsJsonAsync(
            $"/api/v1/wallets/{wallet!.Wallet.Address}/access",
            grantRequest);

        // Assert
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
    }

    #endregion
}

// Using service models directly; define only the response type not present in models
public class AccessCheckResponse
{
    public string WalletAddress { get; set; } = string.Empty;
    public string Subject { get; set; } = string.Empty;
    public string RequiredRight { get; set; } = string.Empty;
    public bool HasAccess { get; set; }
}
