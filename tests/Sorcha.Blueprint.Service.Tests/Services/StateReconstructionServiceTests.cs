// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.Extensions.Logging;
using Sorcha.ServiceClients.Wallet;
using Sorcha.ServiceClients.Register;
using Sorcha.Blueprint.Service.Models;
using Sorcha.Blueprint.Service.Services.Implementation;
using Sorcha.Register.Models;
using System.Text;
using System.Text.Json;
using BlueprintModel = Sorcha.Blueprint.Models.Blueprint;
using ActionModel = Sorcha.Blueprint.Models.Action;
using ParticipantModel = Sorcha.Blueprint.Models.Participant;
using RouteModel = Sorcha.Blueprint.Models.Route;

namespace Sorcha.Blueprint.Service.Tests.Services;

/// <summary>
/// Unit tests for StateReconstructionService
/// </summary>
public class StateReconstructionServiceTests
{
    private readonly Mock<IRegisterServiceClient> _mockRegisterClient;
    private readonly Mock<IWalletServiceClient> _mockWalletClient;
    private readonly Mock<Sorcha.Cryptography.Interfaces.ISymmetricCrypto> _mockSymmetricCrypto;
    private readonly Mock<ILogger<StateReconstructionService>> _mockLogger;
    private readonly StateReconstructionService _service;

    public StateReconstructionServiceTests()
    {
        _mockRegisterClient = new Mock<IRegisterServiceClient>();
        _mockWalletClient = new Mock<IWalletServiceClient>();
        _mockSymmetricCrypto = new Mock<Sorcha.Cryptography.Interfaces.ISymmetricCrypto>();
        _mockLogger = new Mock<ILogger<StateReconstructionService>>();

        _service = new StateReconstructionService(
            _mockRegisterClient.Object,
            _mockWalletClient.Object,
            _mockSymmetricCrypto.Object,
            _mockLogger.Object);
    }

    #region Constructor Tests

    [Fact]
    public void Constructor_WithNullRegisterClient_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new StateReconstructionService(
                null!,
                _mockWalletClient.Object,
                _mockSymmetricCrypto.Object,
                _mockLogger.Object));
    }

    [Fact]
    public void Constructor_WithNullWalletClient_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new StateReconstructionService(
                _mockRegisterClient.Object,
                null!,
                _mockSymmetricCrypto.Object,
                _mockLogger.Object));
    }

    [Fact]
    public void Constructor_WithNullSymmetricCrypto_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new StateReconstructionService(
                _mockRegisterClient.Object,
                _mockWalletClient.Object,
                null!,
                _mockLogger.Object));
    }

    [Fact]
    public void Constructor_WithNullLogger_ThrowsArgumentNullException()
    {
        // Act & Assert
        Assert.Throws<ArgumentNullException>(() =>
            new StateReconstructionService(
                _mockRegisterClient.Object,
                _mockWalletClient.Object,
                _mockSymmetricCrypto.Object,
                null!));
    }

    #endregion

    #region ReconstructAsync Tests

    [Fact]
    public async Task ReconstructAsync_WithNoTransactions_ReturnsEmptyState()
    {
        // Arrange
        var blueprint = CreateTestBlueprint();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["officer"] = "wallet-officer"
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TransactionModel>());

        // Act
        var result = await _service.ReconstructAsync(
            blueprint,
            instanceId,
            currentActionId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(0);
        result.ActionData.Should().BeEmpty();
        result.PreviousTransactionId.Should().BeNull();
    }

    [Fact]
    public async Task ReconstructAsync_WithNonExistentAction_ThrowsInvalidOperationException()
    {
        // Arrange
        var blueprint = CreateTestBlueprint();
        var instanceId = "test-instance";
        var currentActionId = 999; // Non-existent
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>();

        // Act & Assert
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReconstructAsync(
                blueprint,
                instanceId,
                currentActionId,
                registerId,
                delegationToken,
                participantWallets));
    }

    [Fact]
    public async Task ReconstructAsync_WithTransactions_AccumulatesState()
    {
        // Arrange
        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["officer"] = "wallet-officer"
        };

        var tx1Data = JsonSerializer.SerializeToUtf8Bytes(new { loanAmount = 50000, applicantName = "John Doe" });
        var tx1Encrypted = Encoding.UTF8.GetBytes("encrypted-tx1-data");

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[]
                {
                    new PayloadModel
                    {
                        Data = Convert.ToBase64String(tx1Encrypted),
                        WalletAccess = new[] { "wallet-applicant" }
                    }
                }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);

        _mockWalletClient
            .Setup(x => x.DecryptWithDelegationAsync(
                "wallet-applicant",
                tx1Encrypted,
                delegationToken,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(tx1Data);

        // Act
        var result = await _service.ReconstructAsync(
            blueprint,
            instanceId,
            currentActionId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(1);
        result.ActionData.Should().ContainKey("1");
        result.PreviousTransactionId.Should().Be("tx-001");

        // Verify decryption was called
        _mockWalletClient.Verify(
            x => x.DecryptWithDelegationAsync(
                "wallet-applicant",
                It.IsAny<byte[]>(),
                delegationToken,
                It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReconstructAsync_WithDisclosureGroupEnvelope_DecryptsAsLocalParticipant()
    {
        // Feature 137 — the production transaction format is the disclosure-group envelope
        // (Data = JSON { …, "encryptedPayloads": [ { ciphertext, nonce, wrappedKeys:[…] } ] }).
        // Reconstruction must find the group sealed to a local participant wallet, unwrap its
        // symmetric key via the Wallet Service, and symmetric-decrypt the group. This is what
        // lets the owner node recover a cross-node citizen's action-1 payload.

        // Arrange
        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["officer"] = "wallet-officer"   // the acting participant on the owner node
        };

        var wrappedKeyBytes = Encoding.UTF8.GetBytes("wrapped-symmetric-key");
        var symmetricKeyBytes = Encoding.UTF8.GetBytes("the-unwrapped-symmetric-key-3232");
        var ciphertextBytes = Encoding.UTF8.GetBytes("group-ciphertext");
        var nonceBytes = Encoding.UTF8.GetBytes("group-nonce-24bytes-padxxx");
        var plaintextJson = JsonSerializer.SerializeToUtf8Bytes(new { loanAmount = 50000, applicantName = "John Doe" });

        // Build the on-register disclosure-group envelope, sealed to the officer wallet.
        var envelope = new
        {
            type = "action",
            contentEncoding = "encrypted",
            encryptedPayloads = new[]
            {
                new
                {
                    groupId = "g1",
                    disclosedFields = new[] { "loanAmount", "applicantName" },
                    ciphertext = Convert.ToBase64String(ciphertextBytes),
                    nonce = Convert.ToBase64String(nonceBytes),
                    encryptionAlgorithm = "XCHACHA20_POLY1305",
                    wrappedKeys = new[]
                    {
                        new
                        {
                            walletAddress = "wallet-officer",
                            encryptedKey = Convert.ToBase64String(wrappedKeyBytes),
                            algorithm = "ED25519"
                        }
                    }
                }
            }
        };
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(envelope);

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[]
                {
                    // WalletAccess intentionally empty — the disclosure-group format does not
                    // populate it (this is exactly the cross-node case that used to fail).
                    new PayloadModel
                    {
                        Data = Convert.ToBase64String(envelopeBytes),
                        WalletAccess = Array.Empty<string>()
                    }
                }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);

        // Unwrap the symmetric key for the officer wallet (service-to-service unwrap).
        _mockWalletClient
            .Setup(x => x.DecryptWrappedKeyAsync(
                "wallet-officer",
                It.Is<byte[]>(b => b.SequenceEqual(wrappedKeyBytes)),
                "ED25519", // SEC-016 PR 8: the wrap's recorded algorithm is passed through
                null,
                null, // SEC-016 PR 9: a v1 wrap records no wrapVersion ...
                "g1", // ... and the group id is passed through verbatim
                delegationToken,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(symmetricKeyBytes);

        // Symmetric-decrypt the group ciphertext → plaintext action-1 payload.
        _mockSymmetricCrypto
            .Setup(x => x.DecryptAsync(It.IsAny<Sorcha.Cryptography.Models.SymmetricCiphertext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Cryptography.Models.CryptoResult<byte[]>.Success(plaintextJson));

        // Act
        var result = await _service.ReconstructAsync(
            blueprint, instanceId, currentActionId, registerId, delegationToken, participantWallets);

        // Assert — action 1's payload was recovered via the disclosure-group path.
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(1);
        result.ActionData.Should().ContainKey("1");
        result.ActionData["1"].GetProperty("loanAmount").GetInt32().Should().Be(50000);
        result.PreviousTransactionId.Should().Be("tx-001");

        _mockWalletClient.Verify(
            x => x.DecryptWrappedKeyAsync("wallet-officer", It.IsAny<byte[]>(), "ED25519", null, null, "g1", delegationToken, It.IsAny<CancellationToken>()),
            Times.Once);
    }

    [Fact]
    public async Task ReconstructAsync_LegacyEnvelopeCarryingPlaintextHash_StillDecryptsCorrectly()
    {
        // Issue #1695 backward compatibility — every transaction sealed before this change carries
        // a "plaintextHash" field on its disclosure group forever (the ledger is immutable).
        // Decoding MUST still work: this decode path reads only wrappedKeys/ciphertext/nonce and
        // never looks at plaintextHash at all, so a legacy envelope's extra field is simply ignored.
        // (The sibling "disclosedFields" field — dropped in #1684 L1 — is already covered by
        // ReconstructAsync_WithDisclosureGroupEnvelope_DecryptsAsLocalParticipant above, which
        // still carries it unmodified and still passes.)

        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["officer"] = "wallet-officer"
        };

        var wrappedKeyBytes = Encoding.UTF8.GetBytes("wrapped-symmetric-key");
        var symmetricKeyBytes = Encoding.UTF8.GetBytes("the-unwrapped-symmetric-key-3232");
        var ciphertextBytes = Encoding.UTF8.GetBytes("group-ciphertext");
        var nonceBytes = Encoding.UTF8.GetBytes("group-nonce-24bytes-padxxx");
        var plaintextJson = JsonSerializer.SerializeToUtf8Bytes(new { loanAmount = 50000, applicantName = "John Doe" });

        // Legacy shape — both fields #1695/#1684 stop writing are still present, exactly as a
        // pre-change sealed transaction has them.
        var legacyEnvelope = new
        {
            type = "action",
            contentEncoding = "encrypted",
            encryptedPayloads = new[]
            {
                new
                {
                    groupId = "g1",
                    disclosedFields = new[] { "loanAmount", "applicantName" },
                    ciphertext = Convert.ToBase64String(ciphertextBytes),
                    nonce = Convert.ToBase64String(nonceBytes),
                    plaintextHash = Convert.ToBase64String(System.Security.Cryptography.SHA256.HashData(plaintextJson)),
                    encryptionAlgorithm = "XCHACHA20_POLY1305",
                    wrappedKeys = new[]
                    {
                        new
                        {
                            walletAddress = "wallet-officer",
                            encryptedKey = Convert.ToBase64String(wrappedKeyBytes),
                            algorithm = "ED25519"
                        }
                    }
                }
            }
        };
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(legacyEnvelope);

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-legacy-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[]
                {
                    new PayloadModel
                    {
                        Data = Convert.ToBase64String(envelopeBytes),
                        WalletAccess = Array.Empty<string>()
                    }
                }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);

        _mockWalletClient
            .Setup(x => x.DecryptWrappedKeyAsync(
                "wallet-officer",
                It.Is<byte[]>(b => b.SequenceEqual(wrappedKeyBytes)),
                "ED25519", // SEC-016 PR 8: the wrap's recorded algorithm is passed through
                null,
                null, // SEC-016 PR 9: a v1 wrap records no wrapVersion ...
                "g1", // ... and the group id is passed through verbatim
                delegationToken,
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(symmetricKeyBytes);

        _mockSymmetricCrypto
            .Setup(x => x.DecryptAsync(It.IsAny<Sorcha.Cryptography.Models.SymmetricCiphertext>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Sorcha.Cryptography.Models.CryptoResult<byte[]>.Success(plaintextJson));

        // Act
        var result = await _service.ReconstructAsync(
            blueprint, instanceId, currentActionId, registerId, delegationToken, participantWallets);

        // Assert — decodes and decrypts exactly as it would without the legacy fields present.
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(1);
        result.ActionData.Should().ContainKey("1");
        result.ActionData["1"].GetProperty("loanAmount").GetInt32().Should().Be(50000);
        result.PreviousTransactionId.Should().Be("tx-legacy-001");
    }

    [Fact]
    public async Task ReconstructAsync_DevModeRegister_WithPlaintextPayloadsEnvelope_ExtractsFields()
    {
        // Feature 137 — a DevMode register stores payloads as PLAINTEXT (encryption skipped):
        // Data = JSON { type, …, "payloads": { "<wallet>": { …fields… } } }. The owner must
        // recover the prior action's fields (claims + carried holder keys) from this plaintext
        // envelope so cross-node credential issuance can resolve the delivery key — no decryption.
        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["officer"] = "wallet-officer"
        };

        var devModeEnvelope = new
        {
            type = "action",
            blueprintId = "test-blueprint",
            actionId = 1,
            instanceId,
            payloads = new Dictionary<string, object>
            {
                ["wallet-applicant"] = new
                {
                    applicantName = "John Doe",
                    loanAmount = 50000,
                    holderKeys = new { holderJwk = "the-jwk", encryptionPublicKey = "enc-pub-key", algorithm = "ED25519" }
                }
            }
        };
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(devModeEnvelope);

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[]
                {
                    new PayloadModel { Data = Convert.ToBase64String(envelopeBytes), WalletAccess = Array.Empty<string>() }
                }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);
        _mockRegisterClient
            .Setup(x => x.GetRegisterAsync(registerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register { DevMode = true });

        // Act
        var result = await _service.ReconstructAsync(
            blueprint, instanceId, currentActionId, registerId, delegationToken, participantWallets);

        // Assert — fields recovered from plaintext, no decryption attempted.
        result.Should().NotBeNull();
        result.ActionData.Should().ContainKey("1");
        result.ActionData["1"].GetProperty("applicantName").GetString().Should().Be("John Doe");
        result.ActionData["1"].GetProperty("holderKeys").GetProperty("encryptionPublicKey").GetString().Should().Be("enc-pub-key");

        _mockWalletClient.Verify(
            x => x.DecryptWithDelegationAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string>(), It.IsAny<CancellationToken>()),
            Times.Never);
        _mockWalletClient.Verify(
            x => x.DecryptWrappedKeyAsync(It.IsAny<string>(), It.IsAny<byte[]>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int?>(), It.IsAny<string?>(), It.IsAny<string?>(), It.IsAny<CancellationToken>()),
            Times.Never);
    }

    [Fact]
    public async Task ReconstructAsync_NormalRegister_WithPlaintextPayloadsEnvelope_DoesNotReadPlaintext()
    {
        // SECURITY GATE — the plaintext-payloads reconstruction path is allowed ONLY when the
        // register is in DevMode. A Normal/production register must NEVER read a "payloads"
        // envelope as plaintext (that would bypass field-level encryption). With DevMode=false and
        // no encryptedPayloads / WalletAccess, reconstruction must recover nothing.
        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant"
        };

        var plaintextEnvelope = new
        {
            type = "action",
            payloads = new Dictionary<string, object>
            {
                ["wallet-applicant"] = new { applicantName = "John Doe", holderKeys = new { encryptionPublicKey = "enc-pub-key" } }
            }
        };
        var envelopeBytes = JsonSerializer.SerializeToUtf8Bytes(plaintextEnvelope);

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[]
                {
                    new PayloadModel { Data = Convert.ToBase64String(envelopeBytes), WalletAccess = Array.Empty<string>() }
                }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);
        _mockRegisterClient
            .Setup(x => x.GetRegisterAsync(registerId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Sorcha.Register.Models.Register { DevMode = false });

        // Act
        var result = await _service.ReconstructAsync(
            blueprint, instanceId, currentActionId, registerId, delegationToken, participantWallets);

        // Assert — plaintext was NOT read on a Normal register.
        result.Should().NotBeNull();
        result.ActionData.Should().NotContainKey("1");
    }

    [Fact]
    public async Task ReconstructAsync_WithFirstAction_ReturnsEmptyStateWithNoDataNeeded()
    {
        // Arrange
        var blueprint = CreateTestBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 1; // First action - no prior actions needed
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant"
        };

        // Setup register mock to return empty transactions (still needs to be called even for first action)
        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TransactionModel>());

        // Act
        var result = await _service.ReconstructAsync(
            blueprint,
            instanceId,
            currentActionId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(0);
    }

    [Fact]
    public async Task ReconstructAsync_WithMultipleTransactions_OrdersByTimestamp()
    {
        // Arrange
        var blueprint = CreateThreeActionBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 3;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["reviewer"] = "wallet-reviewer"
        };

        var tx1Data = JsonSerializer.SerializeToUtf8Bytes(new { step = "one" });
        var tx2Data = JsonSerializer.SerializeToUtf8Bytes(new { step = "two" });

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-002",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-5),
                MetaData = new TransactionMetaData { ActionId = 2 },
                Payloads = new[] { new PayloadModel { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("enc2")), WalletAccess = new[] { "wallet-reviewer" } } }
            },
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[] { new PayloadModel { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("enc1")), WalletAccess = new[] { "wallet-applicant" } } }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);

        _mockWalletClient
            .Setup(x => x.DecryptWithDelegationAsync(It.IsAny<string>(), It.IsAny<byte[]>(), delegationToken, It.IsAny<CancellationToken>()))
            .ReturnsAsync((string wallet, byte[] data, string token, CancellationToken ct) =>
                wallet == "wallet-applicant" ? tx1Data : tx2Data);

        // Act
        var result = await _service.ReconstructAsync(
            blueprint,
            instanceId,
            currentActionId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        // The most recent transaction ID should be tx-002 (later timestamp after sorting)
        result.PreviousTransactionId.Should().Be("tx-002");
        result.ActionData.Should().ContainKey("1");
        result.ActionData.Should().ContainKey("2");
    }

    [Fact]
    public async Task ReconstructAsync_WithDecryptionFailure_ContinuesWithOtherTransactions()
    {
        // Arrange
        var blueprint = CreateThreeActionBlueprintWithRoutes();
        var instanceId = "test-instance";
        var currentActionId = 3;
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant",
            ["reviewer"] = "wallet-reviewer"
        };

        var tx2Data = JsonSerializer.SerializeToUtf8Bytes(new { step = "two" });

        var transactions = new List<TransactionModel>
        {
            new TransactionModel
            {
                TxId = "tx-001",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-10),
                MetaData = new TransactionMetaData { ActionId = 1 },
                Payloads = new[] { new PayloadModel { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("enc1")), WalletAccess = new[] { "wallet-applicant" } } }
            },
            new TransactionModel
            {
                TxId = "tx-002",
                RegisterId = registerId,
                TimeStamp = DateTime.UtcNow.AddMinutes(-5),
                MetaData = new TransactionMetaData { ActionId = 2 },
                Payloads = new[] { new PayloadModel { Data = Convert.ToBase64String(Encoding.UTF8.GetBytes("enc2")), WalletAccess = new[] { "wallet-reviewer" } } }
            }
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(transactions);

        // First decryption fails
        _mockWalletClient
            .Setup(x => x.DecryptWithDelegationAsync("wallet-applicant", It.IsAny<byte[]>(), delegationToken, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("Decryption failed"));

        // Second decryption succeeds
        _mockWalletClient
            .Setup(x => x.DecryptWithDelegationAsync("wallet-reviewer", It.IsAny<byte[]>(), delegationToken, It.IsAny<CancellationToken>()))
            .ReturnsAsync(tx2Data);

        // Act
        var result = await _service.ReconstructAsync(
            blueprint,
            instanceId,
            currentActionId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        result.ActionCount.Should().Be(1); // Only one successful decryption
        result.ActionData.Should().ContainKey("2");
        result.ActionData.Should().NotContainKey("1");
    }

    #endregion

    #region ReconstructForBranchAsync Tests

    [Fact]
    public async Task ReconstructForBranchAsync_WithValidBranch_ReturnsStateWithBranchContext()
    {
        // Arrange
        var blueprint = CreateTestBlueprint();
        var instanceId = "test-instance";
        var currentActionId = 2;
        var branchId = "branch-a";
        var registerId = "test-register";
        var delegationToken = "test-delegation-token";
        var participantWallets = new Dictionary<string, string>
        {
            ["applicant"] = "wallet-applicant"
        };

        _mockRegisterClient
            .Setup(x => x.GetTransactionsByInstanceIdAsync(registerId, instanceId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new List<TransactionModel>());

        // Act
        var result = await _service.ReconstructForBranchAsync(
            blueprint,
            instanceId,
            currentActionId,
            branchId,
            registerId,
            delegationToken,
            participantWallets);

        // Assert
        result.Should().NotBeNull();
        result.BranchStates.Should().ContainKey(branchId);
        result.BranchStates[branchId].Should().Be(BranchState.Active);
    }

    #endregion

    #region Helper Methods

    private static BlueprintModel CreateTestBlueprint()
    {
        return new BlueprintModel
        {
            Id = "test-blueprint",
            Title = "Test Blueprint",
            Participants = new List<ParticipantModel>
            {
                new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = "wallet-applicant" },
                new ParticipantModel { Id = "officer", Name = "Officer", WalletAddress = "wallet-officer" }
            },
            Actions = new List<ActionModel>
            {
                new ActionModel { Id = 1, Title = "Submit Application", Sender = "applicant" },
                new ActionModel { Id = 2, Title = "Review Application", Sender = "officer" }
            }
        };
    }

    private static BlueprintModel CreateTestBlueprintWithRoutes()
    {
        return new BlueprintModel
        {
            Id = "test-blueprint",
            Title = "Test Blueprint",
            Participants = new List<ParticipantModel>
            {
                new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = "wallet-applicant" },
                new ParticipantModel { Id = "officer", Name = "Officer", WalletAddress = "wallet-officer" }
            },
            Actions = new List<ActionModel>
            {
                new ActionModel
                {
                    Id = 1,
                    Title = "Submit Application",
                    Sender = "applicant",
                    Routes = new List<RouteModel>
                    {
                        new RouteModel { NextActionIds = new List<int> { 2 } }
                    }
                },
                new ActionModel
                {
                    Id = 2,
                    Title = "Review Application",
                    Sender = "officer"
                }
            }
        };
    }

    private static BlueprintModel CreateThreeActionBlueprintWithRoutes()
    {
        return new BlueprintModel
        {
            Id = "test-blueprint",
            Title = "Test Blueprint",
            Participants = new List<ParticipantModel>
            {
                new ParticipantModel { Id = "applicant", Name = "Applicant", WalletAddress = "wallet-applicant" },
                new ParticipantModel { Id = "reviewer", Name = "Reviewer", WalletAddress = "wallet-reviewer" },
                new ParticipantModel { Id = "approver", Name = "Approver", WalletAddress = "wallet-approver" }
            },
            Actions = new List<ActionModel>
            {
                new ActionModel
                {
                    Id = 1,
                    Title = "Submit",
                    Sender = "applicant",
                    Routes = new List<RouteModel>
                    {
                        new RouteModel { NextActionIds = new List<int> { 2 } }
                    }
                },
                new ActionModel
                {
                    Id = 2,
                    Title = "Review",
                    Sender = "reviewer",
                    Routes = new List<RouteModel>
                    {
                        new RouteModel { NextActionIds = new List<int> { 3 } }
                    }
                },
                new ActionModel
                {
                    Id = 3,
                    Title = "Approve",
                    Sender = "approver"
                }
            }
        };
    }

    #endregion
}
