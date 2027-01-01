// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using MongoDB.Driver;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Validator.Core.Validators;
using Testcontainers.MongoDb;
using Xunit;

namespace Sorcha.Register.Storage.MongoDB.Tests;

/// <summary>
/// SEC-016 PR 10d, the storage leg of research F1 against a REAL MongoDB: a transaction and docket
/// carrying signer identity are written through the real <see cref="MongoRegisterRepository"/>
/// (transactions via MongoTransactionDocument, BSON Binary; dockets via the DocketHeader class map),
/// read back the way every GET reads them (straight into <see cref="TransactionModel"/> /
/// <see cref="DocketHeader"/>), and re-verified from what came back.
/// </summary>
public class SignerIdentityMongoIntegrationTests : IAsyncLifetime
{
    private readonly MongoDbContainer _container = new MongoDbBuilder().WithImage("mongo:7.0").Build();
    private MongoRegisterRepository _sut = null!;
    private readonly CryptoModule _crypto = new();

    public async ValueTask InitializeAsync()
    {
        await _container.StartAsync();
        var database = new MongoClient(_container.GetConnectionString()).GetDatabase($"test_{Guid.NewGuid():N}");
        _sut = new MongoRegisterRepository(database, "registers", "transactions", "dockets",
            NullLogger<MongoRegisterRepository>.Instance);
    }

    public async ValueTask DisposeAsync() => await _container.DisposeAsync();

    [Fact]
    public async Task MlDsaTransactionAndDocket_ReverifyAfterARealMongoRoundTrip()
    {
        const string registerId = "signer-mongo-reg";
        var key = (await _crypto.GenerateKeySetAsync(WalletNetworks.ML_DSA_65)).Value!;
        var txId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var payloadHash = Convert.ToHexString(SHA256.HashData("{}"u8.ToArray())).ToLowerInvariant();
        var signature = Base64Url.EncodeToString((await _crypto.SignAsync(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}")),
            (byte)WalletNetworks.ML_DSA_65, key.PrivateKey.Key!)).Value!);
        var ledgerSignature = new LedgerSignature
        {
            Algorithm = "ML-DSA-65",
            PublicKey = Base64Url.EncodeToString(key.PublicKey.Key!),
            Signature = signature,
        };

        await _sut.InsertTransactionAsync(new TransactionModel
        {
            RegisterId = registerId,
            TxId = txId,
            SenderWallet = new WalletUtilities().PublicKeyToWallet(key.PublicKey.Key!, (byte)WalletNetworks.ML_DSA_65)!,
            TimeStamp = DateTime.UtcNow,
            Payloads = [new PayloadModel { Hash = payloadHash, Data = "e30", ContentEncoding = "base64url" }],
            PayloadCount = 1,
            Signature = signature,
            Signatures = [ledgerSignature],
        });

        var docketHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var proposerSig = (await _crypto.SignAsync(
            Convert.FromHexString(docketHash), (byte)WalletNetworks.ML_DSA_65, key.PrivateKey.Key!)).Value!;
        await _sut.InsertDocketAsync(new DocketHeader
        {
            Id = 0,
            RegisterId = registerId,
            Hash = docketHash,
            TransactionIds = [txId],
            ProposerSignature = new LedgerSignature
            {
                Algorithm = "ML-DSA-65",
                PublicKey = ledgerSignature.PublicKey,
                Signature = Base64Url.EncodeToString(proposerSig),
            },
        });

        var storedTx = await _sut.GetTransactionAsync(registerId, txId);
        var storedDocket = await _sut.GetDocketAsync(registerId, 0);
        var verifier = new StoredSignatureVerifier(_crypto);

        storedTx!.Signatures.Should().ContainSingle().Which.Should().BeEquivalentTo(ledgerSignature);
        (await verifier.VerifyTransactionAsync(storedTx)).Verdict.Should().Be(StoredSignatureVerdict.Verified);
        (await verifier.VerifyProposerAsync(storedDocket!)).Verdict.Should().Be(StoredSignatureVerdict.Verified);
    }
}
