// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using FluentAssertions;
using Microsoft.Extensions.Logging;
using Moq;
using Sorcha.ServiceClients.Wallet;
using Sorcha.Tenant.Service.Data;
using Sorcha.Tenant.Service.Models;
using Sorcha.Tenant.Service.Models.Dtos;
using Sorcha.Tenant.Service.Services;
using Sorcha.Tenant.Service.Tests.Helpers;
using System.Text;
using System.Text.Json;
using Xunit;

namespace Sorcha.Tenant.Service.Tests.Services;

public class RegisterInvitationServiceTests : IDisposable
{
    private readonly TenantDbContext _dbContext;
    private readonly Mock<IWalletServiceClient> _walletClientMock = new();
    private readonly Mock<IRegisterSubscriptionService> _subscriptionServiceMock = new();
    private readonly Mock<ILogger<RegisterInvitationService>> _loggerMock = new();
    private readonly RegisterInvitationService _service;

    private readonly Guid _sourceOrgId = Guid.NewGuid();
    private readonly Guid _targetOrgId = Guid.NewGuid();
    private readonly Guid _userId = Guid.NewGuid();
    private const string ValidRegisterId = "abcdef0123456789abcdef0123456789";
    private const string SourceWalletAddress = "srcWalletAddr123";
    // SEC-016 PR 9: the invitation is wrapped to the target wallet's BOUND ML-KEM-768 key, so the
    // target is real key material: a real Ed25519 wallet address, a real KEM key and a real binding.
    // (It was the placeholder "tgtWalletAddr456" with a string-prefix "encryption" mock.)
    private static readonly OrgWalletKeys Target = OrgWalletKeys.Create();
    private static readonly string TargetWalletAddress = Target.Address;

    public RegisterInvitationServiceTests()
    {
        _dbContext = InMemoryDbContextFactory.Create();
        _service = new RegisterInvitationService(
            _dbContext,
            _walletClientMock.Object,
            _subscriptionServiceMock.Object,
            _loggerMock.Object);

        SeedTestData();
    }

    private void SeedTestData()
    {
        // Source org with wallet
        _dbContext.Organizations.Add(new Organization
        {
            Id = _sourceOrgId,
            Name = "Source Org",
            Subdomain = "source-org",
            WalletAddress = SourceWalletAddress,
            PublicKey = "sourcePublicKeyBase64",
            SigningAlgorithm = "ED25519"
        });

        // Target org with wallet
        _dbContext.Organizations.Add(new Organization
        {
            Id = _targetOrgId,
            Name = "Target Org",
            Subdomain = "target-org",
            WalletAddress = TargetWalletAddress,
            PublicKey = "targetPublicKeyBase64",
            SigningAlgorithm = "ED25519"
        });

        // Source org owns the register
        _dbContext.OrganizationRegisterSubscriptions.Add(new OrganizationRegisterSubscription
        {
            OrganizationId = _sourceOrgId,
            RegisterId = ValidRegisterId,
            RegisterName = "Test Register",
            SubscriptionType = SubscriptionType.Owner,
            Status = SubscriptionStatus.Active,
            SubscribedByUserId = _userId,
            SubscribedAt = DateTimeOffset.UtcNow
        });

        _dbContext.SaveChanges();
    }

    private void SetupWalletMocks()
    {
        _walletClientMock.Setup(w => w.GetWalletAsync(TargetWalletAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletInfo
            {
                Address = TargetWalletAddress,
                Name = "target-org-signing",
                PublicKey = "targetPublicKeyBase64",
                Algorithm = "ED25519",
                Status = "Active",
                Owner = $"org:{_targetOrgId}",
                Tenant = _targetOrgId.ToString()
            });

        _walletClientMock.Setup(w => w.GetWalletAsync(SourceWalletAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletInfo
            {
                Address = SourceWalletAddress,
                Name = "source-org-signing",
                PublicKey = "sourcePublicKeyBase64",
                Algorithm = "ED25519",
                Status = "Active",
                Owner = $"org:{_sourceOrgId}",
                Tenant = _sourceOrgId.ToString()
            });

        SetupEncryptionKey(Target);

        // Legacy (version 1) tokens: encrypted to the signing key, opened by the wallet's own key.
        _walletClientMock.Setup(w => w.DecryptPayloadAsync(
                TargetWalletAddress, It.IsAny<byte[]>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, byte[] encrypted, CancellationToken _) =>
            {
                var encStr = Encoding.UTF8.GetString(encrypted);
                if (encStr.StartsWith("encrypted:"))
                    return Convert.FromBase64String(encStr["encrypted:".Length..]);
                throw new InvalidOperationException("Cannot decrypt");
            });

        // The "signature" is bound to what was signed: Verify succeeds only for data Sign saw, so a test
        // that alters a signed field of the token sees the verification fail (SEC-016 PR 9c review).
        _walletClientMock.Setup(w => w.SignDataAsync(
                SourceWalletAddress, It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((_, data, _) => _signedInputs.Add(data))
            .ReturnsAsync(new WalletSignResult
            {
                Signature = Encoding.UTF8.GetBytes("test-signature"),
                PublicKey = Encoding.UTF8.GetBytes("sourcePublicKeyBase64"),
                SignedBy = SourceWalletAddress,
                Algorithm = "ED25519"
            });

        _walletClientMock.Setup(w => w.VerifySignatureAsync(
                "sourcePublicKeyBase64", It.IsAny<string>(), It.IsAny<string>(),
                "ED25519", It.IsAny<CancellationToken>()))
            .ReturnsAsync((string _, string data, string _, string _, CancellationToken _) => _signedInputs.Contains(data));
    }

    /// <summary>What the target's Wallet Service holds: its bound envelope key, and the real v2 unwrap.</summary>
    private void SetupEncryptionKey(OrgWalletKeys org)
    {
        _walletClientMock.Setup(w => w.GetEncryptionKeyAsync(org.Address, It.IsAny<CancellationToken>()))
            .ReturnsAsync(org.EncryptionKeyDto);
        _walletClientMock.Setup(w => w.DecryptWrappedKeyAsync(
                org.Address, It.IsAny<byte[]>(), "ML-KEM-768", 1, 2, Sorcha.Cryptography.Core.PayloadKeyWrap.RegisterInvitationContext,
                It.IsAny<string?>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync((string address, byte[] wrapped, string? _, int? _, int? _, string? context, string? _, CancellationToken _) =>
            {
                var opened = Sorcha.Cryptography.Core.PayloadKeyWrap.UnwrapV2(
                    new Sorcha.Cryptography.Core.PqcEncapsulationProvider(), wrapped, org.KemPrivateKey, context!, address);
                return opened.IsSuccess ? opened.Value! : throw new InvalidOperationException("Cannot decrypt");
            });
    }

    /// <summary>A real org wallet's public material: Ed25519 signing key, address, bound ML-KEM-768 key.</summary>
    private sealed record OrgWalletKeys(string Address, string SigningPublicKey, byte[] KemPrivateKey,
        Sorcha.Wallet.Contracts.Models.WalletEncryptionKeyDto EncryptionKeyDto)
    {
        public static OrgWalletKeys Create()
        {
            var crypto = new Sorcha.Cryptography.Core.CryptoModule();
            Sorcha.Cryptography.Models.KeySet signing;
            string address;
            do
            {
                // SorchaDidIdentifier's org pattern is [A-Za-z1-9]+, which rejects the bech32 character
                // '0' (a pre-existing defect, reported separately); draw until the address parses.
                signing = crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ED25519).GetAwaiter().GetResult().Value!;
                address = new Sorcha.Cryptography.Utilities.WalletUtilities()
                    .PublicKeyToWallet(signing.PublicKey.Key!, (byte)Sorcha.Cryptography.Enums.WalletNetworks.ED25519)!;
            } while (address.Contains('0'));
            var kem = crypto.GenerateKeySetAsync(Sorcha.Cryptography.Enums.WalletNetworks.ML_KEM_768).GetAwaiter().GetResult().Value!;
            var binding = Sorcha.Cryptography.Utilities.EncryptionKeyBinding.Sign(
                address, "ED25519", signing.PrivateKey.Key!, "ML-KEM-768", 1, kem.PublicKey.Key!);
            return new OrgWalletKeys(address, Convert.ToBase64String(signing.PublicKey.Key!), kem.PrivateKey.Key!,
                new Sorcha.Wallet.Contracts.Models.WalletEncryptionKeyDto
                {
                    WalletAddress = address,
                    Algorithm = "ML-KEM-768",
                    KeyVersion = 1,
                    PublicKey = Convert.ToBase64String(kem.PublicKey.Key!),
                    SigningAlgorithm = "ED25519",
                    SigningPublicKey = Convert.ToBase64String(signing.PublicKey.Key!),
                    Binding = Convert.ToBase64String(binding)
                });
        }
    }

    private readonly HashSet<string> _signedInputs = new(StringComparer.Ordinal);

    public void Dispose() => _dbContext.Dispose();

    #region CreateAsync Tests

    [Fact]
    public async Task CreateAsync_ValidRequest_ReturnsInvitationWithToken()
    {
        SetupWalletMocks();
        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}",
            ExpiresInDays = 7
        };

        var result = await _service.CreateAsync(_sourceOrgId, request, _userId);

        result.Should().NotBeNull();
        result.InvitationId.Should().NotBeNullOrEmpty();
        result.InvitationToken.Should().NotBeNullOrEmpty();
        result.RegisterId.Should().Be(ValidRegisterId);
        result.TargetOrgDid.Should().Be($"did:sorcha:org:{TargetWalletAddress}");
        result.ExpiresAt.Should().BeAfter(DateTimeOffset.UtcNow);
    }

    [Fact]
    public async Task CreateAsync_InvalidRegisterId_ThrowsArgumentException()
    {
        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = "not-hex",
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };

        var act = () => _service.CreateAsync(_sourceOrgId, request, _userId);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*32-character lowercase hex*");
    }

    [Fact]
    public async Task CreateAsync_InvalidTargetDid_ThrowsArgumentException()
    {
        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = "did:sorcha:w:someWallet" // wallet DID, not org
        };

        var act = () => _service.CreateAsync(_sourceOrgId, request, _userId);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*organization DID*");
    }

    [Fact]
    public async Task CreateAsync_OrgDoesNotOwnRegister_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();
        var otherOrgId = Guid.NewGuid();
        _dbContext.Organizations.Add(new Organization
        {
            Id = otherOrgId, Name = "Other", Subdomain = "other",
            WalletAddress = "otherAddr"
        });
        await _dbContext.SaveChangesAsync();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };

        var act = () => _service.CreateAsync(otherOrgId, request, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*does not own*");
    }

    [Fact]
    public async Task CreateAsync_OrgWithoutWallet_ThrowsInvalidOperationException()
    {
        var noWalletOrgId = Guid.NewGuid();
        _dbContext.Organizations.Add(new Organization
        {
            Id = noWalletOrgId, Name = "No Wallet Org", Subdomain = "no-wallet"
        });
        await _dbContext.SaveChangesAsync();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };

        var act = () => _service.CreateAsync(noWalletOrgId, request, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*no wallet*");
    }

    [Fact]
    public async Task CreateAsync_ExpiresInDaysOutOfRange_ThrowsArgumentException()
    {
        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}",
            ExpiresInDays = 91
        };

        var act = () => _service.CreateAsync(_sourceOrgId, request, _userId);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*between 1 and 90*");
    }

    [Fact]
    public async Task CreateAsync_RecordsInvitationInDb()
    {
        SetupWalletMocks();
        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };

        var result = await _service.CreateAsync(_sourceOrgId, request, _userId);

        var record = _dbContext.RegisterInvitationRecords
            .FirstOrDefault(r => r.InvitationId == result.InvitationId);
        record.Should().NotBeNull();
        record!.SourceOrgId.Should().Be(_sourceOrgId);
        record.TargetOrgDid.Should().Be($"did:sorcha:org:{TargetWalletAddress}");
        record.Status.Should().Be(RegisterInvitationStatus.Pending);
    }

    #endregion

    #region AcceptAsync Tests

    [Fact]
    public async Task AcceptAsync_ValidToken_CreatesSubscription()
    {
        SetupWalletMocks();

        // Create invitation first
        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        // Accept it
        var acceptRequest = new AcceptInvitationRequest
        {
            InvitationToken = invitation.InvitationToken
        };
        var result = await _service.AcceptAsync(_targetOrgId, acceptRequest, _userId);

        result.Should().NotBeNull();
        result.RegisterId.Should().Be(ValidRegisterId);
        result.SubscriptionStatus.Should().Be("Active");
        result.SourceOrgDid.Should().Contain(SourceWalletAddress);
    }

    [Fact]
    public async Task AcceptAsync_ValidToken_ConsumesNonce()
    {
        SetupWalletMocks();

        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        await _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        _dbContext.InvitationNonces.Should().HaveCount(1);
    }

    [Fact]
    public async Task AcceptAsync_ReplayedToken_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();

        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        // Accept first time
        await _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        // Remove subscription so duplicate check doesn't fire first
        var sub = _dbContext.OrganizationRegisterSubscriptions
            .First(s => s.OrganizationId == _targetOrgId);
        _dbContext.OrganizationRegisterSubscriptions.Remove(sub);
        await _dbContext.SaveChangesAsync();

        // Replay — should be caught by nonce
        var act = () => _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*nonce reuse*");
    }

    [Fact]
    public async Task AcceptAsync_InvalidTokenFormat_ThrowsArgumentException()
    {
        var act = () => _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = "not-valid-base64!@#$" }, _userId);

        await act.Should().ThrowAsync<ArgumentException>()
            .WithMessage("*Invalid invitation token*");
    }

    [Fact]
    public async Task AcceptAsync_InvalidSignature_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();

        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        // Override verify to return false
        _walletClientMock.Setup(w => w.VerifySignatureAsync(
                It.IsAny<string>(), It.IsAny<string>(), It.IsAny<string>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);

        var act = () => _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*signature verification failed*");
    }

    [Fact]
    public async Task AcceptAsync_AlreadySubscribed_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();

        // Pre-create a subscription
        _dbContext.OrganizationRegisterSubscriptions.Add(new OrganizationRegisterSubscription
        {
            OrganizationId = _targetOrgId,
            RegisterId = ValidRegisterId,
            SubscriptionType = SubscriptionType.Public,
            Status = SubscriptionStatus.Active,
            SubscribedByUserId = _userId,
            SubscribedAt = DateTimeOffset.UtcNow
        });
        await _dbContext.SaveChangesAsync();

        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        var act = () => _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*already subscribed*");
    }

    // ---- SEC-016 PR 9: invitations are wrapped to the target's bound ML-KEM-768 key ----

    private static InvitationTokenEnvelope DecodeToken(string token) =>
        JsonSerializer.Deserialize<InvitationTokenEnvelope>(
            Encoding.UTF8.GetString(Microsoft.IdentityModel.Tokens.Base64UrlEncoder.DecodeBytes(token)))!;

    private static string EncodeToken(InvitationTokenEnvelope envelope) =>
        Microsoft.IdentityModel.Tokens.Base64UrlEncoder.Encode(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(envelope)));

    [Fact]
    public async Task CreateAsync_TheTokenIsWrappedToTheTargetsBoundKemKey_AndRecordsIt()
    {
        SetupWalletMocks();

        var invitation = await _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);

        var envelope = DecodeToken(invitation.InvitationToken);
        envelope.Version.Should().Be(2);
        envelope.Algorithm.Should().Be("ML-KEM-768");
        envelope.KeyVersion.Should().Be(1);

        var wrapped = Convert.FromBase64String(envelope.EncryptedPayload);
        var kem = new Sorcha.Cryptography.Core.PqcEncapsulationProvider();
        var opened = Sorcha.Cryptography.Core.PayloadKeyWrap.UnwrapV2(
            kem, wrapped, Target.KemPrivateKey, Sorcha.Cryptography.Core.PayloadKeyWrap.RegisterInvitationContext, TargetWalletAddress);
        opened.IsSuccess.Should().BeTrue("the payload is sealed to the target's envelope key, bound to the invitation context");
        Encoding.UTF8.GetString(opened.Value!).Should().Contain(ValidRegisterId);

        Sorcha.Cryptography.Core.PayloadKeyWrap.UnwrapV2(kem, wrapped, Target.KemPrivateKey, new string('a', 64), TargetWalletAddress)
            .IsSuccess.Should().BeFalse("an invitation wrap never opens as a disclosure-group payload key");
        _walletClientMock.Verify(w => w.EncryptPayloadAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<CancellationToken>()),
            Times.Never, "nothing is encrypted to the signing key any more");
    }

    [Theory]
    [InlineData("NISTP256", "*NIST P-256 wallet*")]
    [InlineData("ED25519", "*holds no ML-KEM-768 envelope-encryption key*")]
    public async Task CreateAsync_ATargetWithNoEnvelopeKey_IsRefusedWithAReason(string targetAlgorithm, string message)
    {
        SetupWalletMocks();
        _walletClientMock.Setup(w => w.GetWalletAsync(TargetWalletAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new WalletInfo
            {
                Address = TargetWalletAddress, Name = "t", PublicKey = "k", Algorithm = targetAlgorithm,
                Status = "Active", Owner = $"org:{_targetOrgId}", Tenant = _targetOrgId.ToString()
            });
        _walletClientMock.Setup(w => w.GetEncryptionKeyAsync(TargetWalletAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync((Sorcha.Wallet.Contracts.Models.WalletEncryptionKeyDto?)null);

        var act = () => _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage(message);
        _dbContext.Set<RegisterInvitationRecord>().Should().BeEmpty("no invitation is recorded when it cannot be encrypted");
    }

    [Fact]
    public async Task CreateAsync_ASubstitutedKemKeyUnderTheTargetsBinding_IsRefused()
    {
        // F9 at the invitation sender: the Wallet Service answers another wallet's KEM key with the
        // target's binding. The binding covers the key, so nothing is wrapped to it.
        SetupWalletMocks();
        var attacker = OrgWalletKeys.Create();
        _walletClientMock.Setup(w => w.GetEncryptionKeyAsync(TargetWalletAddress, It.IsAny<CancellationToken>()))
            .ReturnsAsync(Target.EncryptionKeyDto with { PublicKey = attacker.EncryptionKeyDto.PublicKey });

        var act = () => _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*not bound*");
    }

    [Fact]
    public async Task AcceptAsync_ALegacyVersion1Token_IsStillAccepted()
    {
        // Tokens issued before SEC-016 PR 9 were encrypted to the target's signing key. They still open,
        // through the wallet's own key (the legacy decrypt-only path).
        SetupWalletMocks();
        var payload = new InvitationPayload
        {
            RegisterId = ValidRegisterId,
            SourceOrgDid = $"did:sorcha:org:{SourceWalletAddress}",
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}",
            InvitationId = Guid.NewGuid().ToString(),
            ExpiresAt = DateTimeOffset.UtcNow.AddDays(7),
            Nonce = Guid.NewGuid().ToString()
        };
        var legacyEncrypted = Encoding.UTF8.GetBytes(
            "encrypted:" + Convert.ToBase64String(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(payload))));
        _signedInputs.Add(Convert.ToHexString(legacyEncrypted).ToLowerInvariant()); // v1 signed the payload only
        var legacyToken = EncodeToken(new InvitationTokenEnvelope
        {
            Version = 1,
            Signature = Convert.ToBase64String(Encoding.UTF8.GetBytes("test-signature")),
            EncryptedPayload = Convert.ToBase64String(legacyEncrypted),
            Sender = payload.SourceOrgDid
        });

        var result = await _service.AcceptAsync(_targetOrgId, new AcceptInvitationRequest { InvitationToken = legacyToken }, _userId);

        result.RegisterId.Should().Be(ValidRegisterId);
    }

    [Theory]
    [InlineData("kv")]
    [InlineData("alg")]
    [InlineData("v")]
    public async Task AcceptAsync_AV2TokenWhoseSignedFieldsWereAltered_FailsSignatureVerification(string field)
    {
        // The v2 signature covers v, alg and kv as well as the payload.
        SetupWalletMocks();
        var invitation = await _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);
        var envelope = DecodeToken(invitation.InvitationToken);
        var altered = field switch
        {
            "kv" => envelope with { KeyVersion = 2 },
            "alg" => envelope with { Algorithm = "ML_KEM_768" },
            _ => envelope with { Version = 1 }
        };

        var act = () => _service.AcceptAsync(_targetOrgId, new AcceptInvitationRequest { InvitationToken = EncodeToken(altered) }, _userId);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*signature verification failed*");
    }

    [Fact]
    public void WrapRecipientAddress_IsTheOrgDidsLocator_ForSenderAndAcceptorAlike()
    {
        var fromRequest = RegisterInvitationService.WrapRecipientAddress($"did:sorcha:org:{TargetWalletAddress}");
        var fromAcceptor = RegisterInvitationService.WrapRecipientAddress(
            Sorcha.Register.Models.SorchaDidIdentifier.FromOrganization(TargetWalletAddress).ToString());

        fromRequest.Should().Be(TargetWalletAddress).And.Be(fromAcceptor);
    }

    [Fact]
    public async Task AcceptAsync_AVersion2TokenThatNamesNoKeyVersion_IsRefused()
    {
        SetupWalletMocks();
        var invitation = await _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);
        var stripped = EncodeToken(DecodeToken(invitation.InvitationToken) with { KeyVersion = null });

        var act = () => _service.AcceptAsync(_targetOrgId, new AcceptInvitationRequest { InvitationToken = stripped }, _userId);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*key version*");
    }

    [Fact]
    public async Task AcceptAsync_AVersion2TokenThatNamesNoAlgorithm_IsRefused()
    {
        SetupWalletMocks();
        var invitation = await _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        }, _userId);
        var stripped = EncodeToken(DecodeToken(invitation.InvitationToken) with { Algorithm = null });

        var act = () => _service.AcceptAsync(_targetOrgId, new AcceptInvitationRequest { InvitationToken = stripped }, _userId);

        await act.Should().ThrowAsync<ArgumentException>().WithMessage("*must record the key algorithm*");
    }

    #endregion

    #region ListAsync Tests

    [Fact]
    public async Task ListAsync_SentFilter_ReturnsOnlySentInvitations()
    {
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        await _service.CreateAsync(_sourceOrgId, request, _userId);

        var result = await _service.ListAsync(_sourceOrgId, "sent");

        result.Invitations.Should().HaveCount(1);
        result.Invitations[0].Direction.Should().Be("sent");
    }

    [Fact]
    public async Task ListAsync_ReceivedFilter_ReturnsReceivedInvitations()
    {
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        await _service.CreateAsync(_sourceOrgId, request, _userId);

        var result = await _service.ListAsync(_targetOrgId, "received");

        result.Invitations.Should().HaveCount(1);
        result.Invitations[0].Direction.Should().Be("received");
    }

    [Fact]
    public async Task ListAsync_ResolvesSourceAndTargetOrgNames()
    {
        // Both source and target org names must be populated in the response,
        // independent of which direction filter the caller used.
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        await _service.CreateAsync(_sourceOrgId, request, _userId);

        var sentResult = await _service.ListAsync(_sourceOrgId, "sent");
        sentResult.Invitations.Should().HaveCount(1);
        sentResult.Invitations[0].SourceOrgName.Should().Be("Source Org");
        sentResult.Invitations[0].TargetOrgName.Should().Be("Target Org");

        // Same data shape regardless of direction filter.
        var receivedResult = await _service.ListAsync(_targetOrgId, "received");
        receivedResult.Invitations[0].SourceOrgName.Should().Be("Source Org");
        receivedResult.Invitations[0].TargetOrgName.Should().Be("Target Org");
    }

    [Fact]
    public async Task ListAsync_TargetOrgUnknown_LeavesTargetOrgNameNull()
    {
        // Defensive: if the target org's wallet isn't in this tenant DB, name
        // can't be resolved — must not throw, must return null.
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        await _service.CreateAsync(_sourceOrgId, request, _userId);

        // Drop the target org so it's no longer resolvable.
        var targetOrg = _dbContext.Organizations.First(o => o.Id == _targetOrgId);
        _dbContext.Organizations.Remove(targetOrg);
        await _dbContext.SaveChangesAsync();

        var result = await _service.ListAsync(_sourceOrgId, "sent");
        result.Invitations[0].SourceOrgName.Should().Be("Source Org");
        result.Invitations[0].TargetOrgName.Should().BeNull();
    }

    [Fact]
    public async Task ListAsync_MultipleDistinctTargets_AllNamesResolved()
    {
        // With multiple distinct target orgs, every result row must have its
        // SourceOrgName and TargetOrgName populated. Backs the batched-lookup
        // implementation: a per-record DB call would still pass this test on
        // correctness, but would regress on query count — the named-this-way
        // failure mode is "names go missing", which a future contributor
        // changing the projection might trip.
        SetupWalletMocks();

        var targetOrgIds = new[] { Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid() };
        var targetKeys = new[] { OrgWalletKeys.Create(), OrgWalletKeys.Create(), OrgWalletKeys.Create() };
        var targetWallets = targetKeys.Select(k => k.Address).ToArray();
        for (int i = 0; i < targetOrgIds.Length; i++)
        {
            _dbContext.Organizations.Add(new Organization
            {
                Id = targetOrgIds[i],
                Name = $"Target Org {(char)('A' + i)}",
                Subdomain = $"target-{i}",
                WalletAddress = targetWallets[i],
                PublicKey = "k",
                SigningAlgorithm = "ED25519"
            });
            _walletClientMock.Setup(w => w.GetWalletAsync(targetWallets[i], It.IsAny<CancellationToken>()))
                .ReturnsAsync(new Sorcha.ServiceClients.Wallet.WalletInfo
                {
                    Address = targetWallets[i],
                    Name = $"Target {(char)('A' + i)}",
                    PublicKey = "k",
                    Algorithm = "ED25519",
                    Status = "Active",
                    Owner = $"org:{targetOrgIds[i]}",
                    Tenant = targetOrgIds[i].ToString()
                });
            SetupEncryptionKey(targetKeys[i]);
        }
        await _dbContext.SaveChangesAsync();

        foreach (var wallet in targetWallets)
        {
            await _service.CreateAsync(_sourceOrgId, new CreateRegisterInvitationRequest
            {
                RegisterId = ValidRegisterId,
                TargetOrgDid = $"did:sorcha:org:{wallet}"
            }, _userId);
        }

        var result = await _service.ListAsync(_sourceOrgId, "sent");
        result.Invitations.Should().HaveCount(3);
        result.Invitations.Should().AllSatisfy(i =>
        {
            i.SourceOrgName.Should().Be("Source Org");
            i.TargetOrgName.Should().StartWith("Target Org ");
        });
    }

    #endregion

    #region RevokeAsync Tests

    [Fact]
    public async Task RevokeAsync_PendingInvitation_SetsStatusToRevoked()
    {
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, request, _userId);

        await _service.RevokeAsync(_sourceOrgId, invitation.InvitationId);

        var record = _dbContext.RegisterInvitationRecords
            .First(r => r.InvitationId == invitation.InvitationId);
        record.Status.Should().Be(RegisterInvitationStatus.Revoked);
        record.RevokedAt.Should().NotBeNull();
    }

    [Fact]
    public async Task RevokeAsync_AlreadyAccepted_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();

        var createRequest = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, createRequest, _userId);

        // Accept it
        await _service.AcceptAsync(_targetOrgId,
            new AcceptInvitationRequest { InvitationToken = invitation.InvitationToken }, _userId);

        // Try to revoke
        var act = () => _service.RevokeAsync(_sourceOrgId, invitation.InvitationId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*Cannot revoke*");
    }

    [Fact]
    public async Task RevokeAsync_NotFound_ThrowsInvalidOperationException()
    {
        var act = () => _service.RevokeAsync(_sourceOrgId, "nonexistent-id");

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not found*");
    }

    [Fact]
    public async Task RevokeAsync_DifferentOrg_ThrowsInvalidOperationException()
    {
        SetupWalletMocks();

        var request = new CreateRegisterInvitationRequest
        {
            RegisterId = ValidRegisterId,
            TargetOrgDid = $"did:sorcha:org:{TargetWalletAddress}"
        };
        var invitation = await _service.CreateAsync(_sourceOrgId, request, _userId);

        var act = () => _service.RevokeAsync(_targetOrgId, invitation.InvitationId);

        await act.Should().ThrowAsync<InvalidOperationException>()
            .WithMessage("*not found*");
    }

    #endregion
}
