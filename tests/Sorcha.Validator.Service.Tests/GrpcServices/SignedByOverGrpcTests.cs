// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Validator.Service.GrpcServices;
using Sorcha.Validator.Service.Services;
using Transaction = Sorcha.Validator.Service.Models.Transaction;

namespace Sorcha.Validator.Service.Tests.GrpcServices;

/// <summary>
/// SEC-016 PR 10e. A confirming validator receives the proposer's transactions over gRPC
/// (<see cref="ConsensusEngine.MapTransactionToProto"/> → <see cref="ValidatorGrpcService.MapProtoToTransaction"/>)
/// and re-runs the full <c>ValidationEngine</c> on them (<c>DocketConfirmer</c>). The proto
/// <c>Signature</c> carried no <c>signed_by</c>, so on a confirmer every transaction arrived with no
/// signer claim, and no confirmer could apply the address anchor, replay protection or revocation
/// authority to it. (The sequence number, previous transaction id and recipients were a separate gap,
/// closed in SEC-016 PR 11c — <see cref="ChainFieldsOverGrpcTests"/>.)
/// </summary>
public class SignedByOverGrpcTests
{
    private readonly CryptoModule _crypto = new();

    [Fact]
    public async Task SignedBy_SurvivesTheProposerToConfirmerWire()
    {
        var (tx, address) = await SignedAsync();

        var received = ValidatorGrpcService.MapProtoToTransaction(ConsensusEngine.MapTransactionToProto(tx));

        received.Signatures.Single().SignedBy.Should().Be(address);
    }

    [Fact]
    public async Task AbsentSignedBy_StaysAbsent_NotEmptyString()
    {
        var (tx, _) = await SignedAsync(signedBy: null);

        var received = ValidatorGrpcService.MapProtoToTransaction(ConsensusEngine.MapTransactionToProto(tx));

        received.Signatures.Single().SignedBy.Should().BeNull();
    }

    private async Task<(Transaction Tx, string Address)> SignedAsync(string? signedBy = "<own>")
    {
        var keys = (await _crypto.GenerateKeySetAsync(WalletNetworks.ED25519)).Value!;
        var address = new WalletUtilities().PublicKeyToWallet(keys.PublicKey.Key!, (byte)WalletNetworks.ED25519)!;
        var payload = JsonSerializer.Deserialize<JsonElement>("""{"note":"10e"}""");
        var payloadHash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload.GetRawText()))).ToLowerInvariant();
        var txId = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)).ToLowerInvariant();
        var signature = (await _crypto.SignAsync(
            SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}")), (byte)WalletNetworks.ED25519, keys.PrivateKey.Key!)).Value!;

        return (new Transaction
        {
            TransactionId = txId,
            RegisterId = "test-register",
            BlueprintId = "bp-1",
            ActionId = "1",
            Payload = payload,
            PayloadHash = payloadHash,
            CreatedAt = DateTimeOffset.UtcNow,
            SequenceNumber = 1,
            Signatures =
            [
                new RegisterSignature
                {
                    PublicKey = keys.PublicKey.Key!,
                    SignatureValue = signature,
                    Algorithm = "ED25519",
                    SignedAt = DateTimeOffset.UtcNow,
                    SignedBy = signedBy == "<own>" ? address : signedBy,
                }
            ],
        }, address);
    }
}
