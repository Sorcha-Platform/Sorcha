// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Serialization;
using Sorcha.Validator.Service.Models;
using Sorcha.Validator.Service.Services;
using Transaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Validator.Service.Tests.Services;

/// <summary>
/// SEC-016 PR 10 golden vectors. Persisting who signed (<c>TransactionModel.Signatures[]</c>,
/// <c>DocketHeader.ProposerSignature</c>) must not move any existing ledger hash, and must not change
/// the serialized bytes of any existing (legacy-shaped) document.
/// </summary>
/// <remarks>
/// <para>
/// Every expected value below is a <b>literal</b>, captured by running this file against master
/// BEFORE the signer-identity fields existed (committed first, on its own). The same literals must
/// still pass after the change. Computing "before" and "after" in one run would prove nothing.
/// </para>
/// <para>
/// The hashes go through the real <see cref="DocketRegisterProjection"/>: the Merkle leaf is computed
/// from what the projection PERSISTS (TxId, payload hash, timestamp), exactly as the Register's
/// <c>DocketMerkleCommitment</c> recomputes it, so a projection change that leaked a signer field into
/// any of those would move the leaf.
/// </para>
/// </remarks>
public class SignerIdentityGoldenVectorTests
{
    private static readonly DateTimeOffset FixedAt = new(2026, 12, 1, 10, 30, 0, TimeSpan.Zero);

    // Captured on master (pre-SEC-016 PR 10).
    private const string ExpectedLeaf = "6697aa8ffeba78534119888efdbdd39239b58df4d95edf94bea6ccea63cb5185";
    private const string ExpectedMerkleRoot = "6697aa8ffeba78534119888efdbdd39239b58df4d95edf94bea6ccea63cb5185";
    private const string ExpectedDocketHash = "55f403e6d20a7903635636584f49faf0ae0b32be6728a709ab541383172524fd";

    /// <summary>A legacy transaction document exactly as the Register serves it (canonical options).</summary>
    private const string LegacyTransactionCanonicalJson = """{"@context":"https://sorcha.dev/contexts/blockchain/v1.jsonld","@type":"Transaction","registerId":"aebf26362e079087571ac0932d4db973","txId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","prevTxId":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","docketNumber":7,"version":1,"senderWallet":"ws11qpgd645hexamplesenderaddress","recipientsWallets":["ws11qrecipient"],"timeStamp":"2026-12-01T10:30:00Z","metaData":{"registerId":"aebf26362e079087571ac0932d4db973","transactionType":0,"blueprintId":"bp-1","actionId":1},"payloadCount":1,"payloads":[{"walletAccess":[],"payloadSize":7,"hash":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","data":"eyJhIjoxfQ","contentEncoding":"base64url"}],"signature":"AQIDBAUG"}""";

    /// <summary>A legacy docket header exactly as the Register serves it (web options).</summary>
    private const string LegacyDocketHeaderWebJson = """{"id":7,"registerId":"aebf26362e079087571ac0932d4db973","previousHash":"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd","hash":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","transactionIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"timeStamp":"2026-12-01T10:30:00Z","state":0,"metaData":null,"proposerValidatorId":"validator-1","merkleRoot":"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff","votes":[]}""";

    [Fact]
    public void ProjectedTransaction_MerkleLeafRootAndDocketHash_DoNotMove()
    {
        var hasher = new DocketHasher(new HashProvider());
        var merkle = new MerkleTree(new HashProvider());

        var model = DocketRegisterProjection.ToDocketModel(CreateDocket());
        var tx = model.Transactions.Single();

        var leaf = hasher.ComputeTransactionHash(
            tx.TxId, tx.Payloads[0].Hash, new DateTimeOffset(tx.TimeStamp, TimeSpan.Zero));
        var root = merkle.ComputeMerkleRoot([leaf]);
        var docketHash = hasher.ComputeDocketHash(
            model.RegisterId, model.DocketNumber, model.PreviousHash, root, model.CreatedAt);

        leaf.Should().Be(ExpectedLeaf);
        root.Should().Be(ExpectedMerkleRoot);
        docketHash.Should().Be(ExpectedDocketHash);
    }

    [Fact]
    public void LegacyTransactionDocument_RoundTripsByteIdentical_UnderCanonicalOptions()
    {
        var legacy = JsonSerializer.Deserialize<TransactionModel>(
            LegacyTransactionCanonicalJson, RegisterSerializationOptions.Canonical)!;

        JsonSerializer.Serialize(legacy, RegisterSerializationOptions.Canonical)
            .Should().Be(LegacyTransactionCanonicalJson);
    }

    [Fact]
    public void LegacyTransactionDocument_SerializesIdentically_UnderEveryOptionsSetInUse()
    {
        var legacy = CreateLegacyTransaction();

        JsonSerializer.Serialize(legacy, RegisterSerializationOptions.Canonical)
            .Should().Be(LegacyTransactionCanonicalJson);
        JsonSerializer.Serialize(legacy, SorchaJson.Options)
            .Should().Be("""{"@context":"https://sorcha.dev/contexts/blockchain/v1.jsonld","@type":"Transaction","@id":null,"registerId":"aebf26362e079087571ac0932d4db973","txId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","prevTxId":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","docketNumber":7,"version":1,"senderWallet":"ws11qpgd645hexamplesenderaddress","recipientsWallets":["ws11qrecipient"],"timeStamp":"2026-12-01T10:30:00Z","metaData":{"registerId":"aebf26362e079087571ac0932d4db973","transactionType":"control","blueprintId":"bp-1","instanceId":null,"actionId":1,"routingDecision":null,"trackingData":null},"payloadCount":1,"payloads":[{"walletAccess":[],"payloadSize":7,"hash":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","data":"eyJhIjoxfQ","payloadFlags":null,"iv":null,"challenges":null,"contentType":null,"contentEncoding":"base64url"}],"signature":"AQIDBAUG"}""");
        JsonSerializer.Serialize(legacy)
            .Should().Be("""{"@context":"https://sorcha.dev/contexts/blockchain/v1.jsonld","@type":"Transaction","@id":null,"RegisterId":"aebf26362e079087571ac0932d4db973","TxId":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","PrevTxId":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","DocketNumber":7,"Version":1,"SenderWallet":"ws11qpgd645hexamplesenderaddress","RecipientsWallets":["ws11qrecipient"],"TimeStamp":"2026-12-01T10:30:00Z","MetaData":{"RegisterId":"aebf26362e079087571ac0932d4db973","TransactionType":0,"BlueprintId":"bp-1","InstanceId":null,"ActionId":1,"RoutingDecision":null,"TrackingData":null},"PayloadCount":1,"Payloads":[{"WalletAccess":[],"PayloadSize":7,"Hash":"cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc","Data":"eyJhIjoxfQ","PayloadFlags":null,"IV":null,"Challenges":null,"ContentType":null,"ContentEncoding":"base64url"}],"Signature":"AQIDBAUG"}""");
    }

    [Fact]
    public void LegacyDocketHeader_SerializesIdentically_UnderEveryOptionsSetInUse()
    {
        var header = CreateLegacyDocketHeader();

        JsonSerializer.Serialize(header, new JsonSerializerOptions(JsonSerializerDefaults.Web))
            .Should().Be(LegacyDocketHeaderWebJson);
        JsonSerializer.Serialize(header, SorchaJson.Options)
            .Should().Be("""{"id":7,"registerId":"aebf26362e079087571ac0932d4db973","previousHash":"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd","hash":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","transactionIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"timeStamp":"2026-12-01T10:30:00Z","state":"init","metaData":null,"proposerValidatorId":"validator-1","merkleRoot":"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff","votes":[]}""");
        JsonSerializer.Serialize(header)
            .Should().Be("""{"Id":7,"RegisterId":"aebf26362e079087571ac0932d4db973","PreviousHash":"dddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddddd","Hash":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","TransactionIds":["aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa"],"TimeStamp":"2026-12-01T10:30:00Z","State":0,"MetaData":null,"ProposerValidatorId":"validator-1","MerkleRoot":"ffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff","Votes":[]}""");
    }

    [Fact]
    public void LegacyDocketHeader_RoundTripsByteIdentical_UnderWebOptions()
    {
        var web = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var header = JsonSerializer.Deserialize<DocketHeader>(LegacyDocketHeaderWebJson, web)!;

        JsonSerializer.Serialize(header, web).Should().Be(LegacyDocketHeaderWebJson);
    }


    internal static TransactionModel CreateLegacyTransaction() => new()
    {
        RegisterId = "aebf26362e079087571ac0932d4db973",
        TxId = new string('a', 64),
        PrevTxId = new string('b', 64),
        DocketNumber = 7,
        SenderWallet = "ws11qpgd645hexamplesenderaddress",
        RecipientsWallets = ["ws11qrecipient"],
        TimeStamp = FixedAt.UtcDateTime,
        MetaData = new TransactionMetaData
        {
            RegisterId = "aebf26362e079087571ac0932d4db973",
            BlueprintId = "bp-1",
            ActionId = 1,
        },
        PayloadCount = 1,
        Payloads =
        [
            new PayloadModel
            {
                Data = "eyJhIjoxfQ",
                Hash = new string('c', 64),
                PayloadSize = 7,
                ContentEncoding = "base64url",
            }
        ],
        Signature = "AQIDBAUG",
    };

    internal static DocketHeader CreateLegacyDocketHeader() => new()
    {
        Id = 7,
        RegisterId = "aebf26362e079087571ac0932d4db973",
        PreviousHash = new string('d', 64),
        Hash = new string('e', 64),
        TransactionIds = [new string('a', 64)],
        TimeStamp = FixedAt.UtcDateTime,
        ProposerValidatorId = "validator-1",
        MerkleRoot = new string('f', 64),
    };

    internal static Docket CreateDocket() => new()
    {
        DocketId = "docket-1",
        RegisterId = "aebf26362e079087571ac0932d4db973",
        DocketNumber = 7,
        DocketHash = new string('e', 64),
        PreviousHash = new string('d', 64),
        MerkleRoot = new string('f', 64),
        CreatedAt = FixedAt,
        ProposerValidatorId = "validator-1",
        Status = DocketStatus.Confirmed,
        ProposerSignature = new RegisterSignature
        {
            PublicKey = [9, 9, 9],
            SignatureValue = [8, 8, 8],
            Algorithm = "ED25519",
            SignedAt = FixedAt,
        },
        Transactions =
        [
            new Transaction
            {
                TransactionId = new string('a', 64),
                RegisterId = "aebf26362e079087571ac0932d4db973",
                BlueprintId = "bp-1",
                ActionId = "1",
                Payload = JsonSerializer.Deserialize<JsonElement>("{\"a\":1}"),
                PayloadHash = new string('c', 64),
                CreatedAt = FixedAt,
                PreviousTransactionId = new string('b', 64),
                Signatures =
                [
                    new RegisterSignature
                    {
                        PublicKey = [1, 2, 3],
                        SignatureValue = [4, 5, 6],
                        Algorithm = "ED25519",
                        SignedAt = FixedAt,
                        SignedBy = "ws11qpgd645hexamplesenderaddress",
                    }
                ],
            }
        ],
    };
}
