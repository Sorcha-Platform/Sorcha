// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Reflection;
using FluentAssertions;
using MongoDB.Bson;
using Sorcha.Register.Models;
using Sorcha.Register.Storage.MongoDB.Mappers;
using Xunit;

namespace Sorcha.Register.Storage.MongoDB.Tests.Serialization;

/// <summary>
/// SEC-016 PR 10 golden vectors for what MongoDB stores. Adding signer identity
/// (<c>TransactionModel.Signatures[]</c>, <c>DocketHeader.ProposerSignature</c>) must leave the BSON of
/// a legacy-shaped transaction and docket byte-identical: omit-when-null, never a stored <c>null</c>.
/// </summary>
/// <remarks>
/// The hex literals were captured on master BEFORE the fields existed (committed first, on its own).
/// </remarks>
public class SignerIdentityBsonGoldenVectorTests
{
    private static readonly DateTime FixedAt = new(2026, 12, 1, 10, 30, 0, DateTimeKind.Utc);

    private const string ExpectedTransactionBsonHex =
        "6503000002436F6E74657874003100000068747470733A2F2F736F726368612E6465762F636F6E74657874732F626C6F636B636861696E2F76312E6A736F6E6C64000254797065000C0000005472616E73616374696F6E000A496400025265676973746572496400210000006165626632363336326530373930383735373161633039333264346462393733000254784964004100000061616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161000250726576547849640041000000626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262626262620012446F636B65744E756D6265720007000000000000001056657273696F6E00010000000253656E64657257616C6C657400210000007773313171706764363435686578616D706C6573656E646572616464726573730004526563697069656E747357616C6C657473001B0000000230000F0000007773313171726563697069656E7400000954696D655374616D700040782731A2010000034D65746144617461009A00000002526567697374657249640021000000616562663236333632653037393038373537316163303933326434646239373300105472616E73616374696F6E54797065000000000002426C75657072696E744964000500000062702D31000A496E7374616E636549640010416374696F6E496400010000000A526F7574696E674465636973696F6E000A547261636B696E67446174610000125061796C6F6164436F756E74000100000000000000045061796C6F61647300CC000000033000C40000000457616C6C6574416363657373000500000000125061796C6F616453697A65000700000000000000054861736800300000000071C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C71C05446174610007000000007B2261223A317D0A5061796C6F6164466C616773000A4956000A4368616C6C656E676573000A436F6E74656E74547970650002436F6E74656E74456E636F64696E67000A00000062617365363475726C000000055369676E617475726500060000000001020304050600";
    private const string ExpectedDocketBsonHex =
        "E8010000125F6964000700000000000000025265676973746572496400210000006165626632363336326530373930383735373161633039333264346462393733000250726576696F75734861736800410000006464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646464646400024861736800410000006565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656565656500045472616E73616374696F6E496473004D000000023000410000006161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616161616100000954696D655374616D700040782731A201000010537461746500000000000A4D65746144617461000250726F706F73657256616C696461746F724964000C00000076616C696461746F722D3100024D65726B6C65526F6F740041000000666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666666660004566F74657300050000000000";

    private static void RegisterRepositoryClassMaps() =>
        typeof(MongoRegisterRepository)
            .GetMethod("RegisterBsonClassMaps", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);

    [Fact]
    public void LegacyTransaction_StoredBson_IsByteIdentical()
    {
        RegisterRepositoryClassMaps();

        var document = MongoDocumentMapper.ToMongoDocument(LegacyTransaction());

        Convert.ToHexString(document.ToBson()).Should().Be(ExpectedTransactionBsonHex);
    }

    [Fact]
    public void LegacyDocketHeader_StoredBson_IsByteIdentical()
    {
        RegisterRepositoryClassMaps();

        Convert.ToHexString(LegacyDocketHeader().ToBson()).Should().Be(ExpectedDocketBsonHex);
    }

    private static TransactionModel LegacyTransaction() => new()
    {
        RegisterId = "aebf26362e079087571ac0932d4db973",
        TxId = new string('a', 64),
        PrevTxId = new string('b', 64),
        DocketNumber = 7,
        SenderWallet = "ws11qpgd645hexamplesenderaddress",
        RecipientsWallets = ["ws11qrecipient"],
        TimeStamp = FixedAt,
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

    private static DocketHeader LegacyDocketHeader() => new()
    {
        Id = 7,
        RegisterId = "aebf26362e079087571ac0932d4db973",
        PreviousHash = new string('d', 64),
        Hash = new string('e', 64),
        TransactionIds = [new string('a', 64)],
        TimeStamp = FixedAt,
        ProposerValidatorId = "validator-1",
        MerkleRoot = new string('f', 64),
    };
}

/// <summary>
/// SEC-016 PR 10: signer identity survives what MongoDB stores and reads back (the mapper plus BSON).
/// </summary>
public class SignerIdentityBsonRoundTripTests
{
    private static void RegisterRepositoryClassMaps() =>
        typeof(MongoRegisterRepository)
            .GetMethod("RegisterBsonClassMaps", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);

    [Fact]
    public void TransactionSignatures_RoundTripThroughStoredBson()
    {
        RegisterRepositoryClassMaps();
        var signatures = new List<LedgerSignature>
        {
            new() { Algorithm = "ML-DSA-65", PublicKey = "AQID", Signature = "BAUG" },
            new() { Algorithm = "ED25519", PublicKey = "Bwg", Signature = "CQo" },
        };
        var tx = new TransactionModel { TxId = new string('a', 64), Signature = "BAUG", Signatures = signatures };

        var bson = MongoDocumentMapper.ToMongoDocument(tx).ToBson();
        var read = MongoDocumentMapper.ToTransactionModel(
            global::MongoDB.Bson.Serialization.BsonSerializer.Deserialize<Sorcha.Register.Storage.MongoDB.Models.MongoTransactionDocument>(bson));

        read.Signatures.Should().BeEquivalentTo(signatures, o => o.WithStrictOrdering());
    }

    [Fact]
    public void LegacyTransaction_ReadsBackWithNoSignatures()
    {
        RegisterRepositoryClassMaps();
        var bson = MongoDocumentMapper.ToMongoDocument(new TransactionModel { TxId = new string('a', 64) }).ToBson();

        var read = MongoDocumentMapper.ToTransactionModel(
            global::MongoDB.Bson.Serialization.BsonSerializer.Deserialize<Sorcha.Register.Storage.MongoDB.Models.MongoTransactionDocument>(bson));

        read.Signatures.Should().BeNull();
    }

    [Fact]
    public void DocketProposerSignature_RoundTripsThroughStoredBson()
    {
        RegisterRepositoryClassMaps();
        var header = new DocketHeader
        {
            Id = 3,
            Hash = new string('e', 64),
            ProposerSignature = new LedgerSignature { Algorithm = "ML-DSA-65", PublicKey = "AQID", Signature = "BAUG" },
        };

        var read = global::MongoDB.Bson.Serialization.BsonSerializer.Deserialize<DocketHeader>(header.ToBson());

        read.ProposerSignature.Should().BeEquivalentTo(header.ProposerSignature);
    }
}

/// <summary>
/// The repository reads stored transaction documents straight into <see cref="TransactionModel"/>
/// (not through <c>MongoTransactionDocument</c>). The signer keys are stored as BSON Binary; the
/// model's members are strings. This is the read path every GET of a transaction takes.
/// </summary>
public class SignerIdentityStoredDocumentReadTests
{
    private static void RegisterRepositoryClassMaps() =>
        typeof(MongoRegisterRepository)
            .GetMethod("RegisterBsonClassMaps", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);

    [Fact]
    public void StoredTransactionWithSignatures_ReadsStraightIntoTransactionModel()
    {
        RegisterRepositoryClassMaps();
        var signatures = new List<LedgerSignature>
        {
            new() { Algorithm = "ML-DSA-65", PublicKey = "AQID", Signature = "BAUG" },
        };
        var stored = MongoDocumentMapper.ToMongoDocument(
            new TransactionModel { TxId = new string('a', 64), Signature = "BAUG", Signatures = signatures }).ToBson();

        var read = global::MongoDB.Bson.Serialization.BsonSerializer.Deserialize<TransactionModel>(stored);

        read.Signatures.Should().BeEquivalentTo(signatures);
        read.Signature.Should().Be("BAUG");
    }
}

/// <summary>
/// Rollback safety for the next additive docket field: a stored docket carrying an element this build
/// does not know still reads.
/// </summary>
public class DocketHeaderForwardCompatibilityTests
{
    [Fact]
    public void StoredDocketWithAnUnknownElement_StillReads()
    {
        typeof(MongoRegisterRepository)
            .GetMethod("RegisterBsonClassMaps", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, null);
        var stored = new DocketHeader { Id = 9, Hash = new string('e', 64) }.ToBsonDocument();
        stored.Add("SomeFutureField", "value");

        var read = () => global::MongoDB.Bson.Serialization.BsonSerializer.Deserialize<DocketHeader>(stored);

        read.Should().NotThrow();
        read().Id.Should().Be(9);
    }
}
