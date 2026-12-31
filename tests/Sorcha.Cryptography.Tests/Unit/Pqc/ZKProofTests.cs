// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using FluentAssertions;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Models;
using Xunit;

namespace Sorcha.Cryptography.Tests.Unit.Pqc;

/// <summary>
/// Tests for zero-knowledge proof providers: ZK inclusion proofs and range proofs.
/// Validates proof generation, verification, soundness (invalid proofs rejected),
/// and proof sizes.
/// </summary>
public class ZKInclusionProofTests
{
    private readonly ZKInclusionProofProvider _provider = new();

    [Fact]
    public void GenerateInclusionProof_ValidInputs_ProducesValidProof()
    {
        // Arrange
        var txHash = SHA256.HashData("test-transaction-data"u8.ToArray());
        var merkleRoot = SHA256.HashData("merkle-root-data"u8.ToArray());
        var merkleProofPath = new[]
        {
            SHA256.HashData("sibling-1"u8.ToArray()),
            SHA256.HashData("sibling-2"u8.ToArray())
        };

        // Act
        var proof = _provider.GenerateInclusionProof(txHash, merkleRoot, merkleProofPath, "docket-001");

        // Assert
        proof.Should().NotBeNull();
        proof.DocketId.Should().Be("docket-001");
        proof.MerkleRoot.Should().BeEquivalentTo(merkleRoot);
        proof.Commitment.Should().NotBeNullOrEmpty();
        proof.ProofData.Should().HaveCount(96); // challenge + sv + sr
        proof.MerkleProofPath.Should().HaveCount(2);
        proof.VerificationKey.Should().NotBeNullOrEmpty();
    }

    [Fact]
    public void VerifyInclusionProof_ValidProof_ReturnsValid()
    {
        // Arrange
        var txHash = SHA256.HashData("transaction-payload"u8.ToArray());
        var merkleRoot = SHA256.HashData("root"u8.ToArray());
        var proof = _provider.GenerateInclusionProof(txHash, merkleRoot, [], "docket-002");

        // Act
        var result = _provider.VerifyInclusionProof(proof);

        // Assert
        result.IsValid.Should().BeTrue();
        result.Message.Should().Contain("verified");
    }

    [Fact]
    public void VerifyInclusionProof_TamperedProofData_ReturnsInvalid()
    {
        // Arrange
        var txHash = SHA256.HashData("transaction"u8.ToArray());
        var merkleRoot = SHA256.HashData("root"u8.ToArray());
        var proof = _provider.GenerateInclusionProof(txHash, merkleRoot, [], "docket-003");

        // Tamper with the Schnorr proof
        proof.ProofData[50] ^= 0xFF;

        // Act
        var result = _provider.VerifyInclusionProof(proof);

        // Assert
        result.IsValid.Should().BeFalse();
        result.Message.Should().Contain("failed");
    }

    [Fact]
    public void GenerateInclusionProof_DifferentTransactions_ProduceDifferentCommitments()
    {
        // Arrange
        var txHash1 = SHA256.HashData("transaction-1"u8.ToArray());
        var txHash2 = SHA256.HashData("transaction-2"u8.ToArray());
        var root = SHA256.HashData("root"u8.ToArray());

        // Act
        var proof1 = _provider.GenerateInclusionProof(txHash1, root, [], "d1");
        var proof2 = _provider.GenerateInclusionProof(txHash2, root, [], "d2");

        // Assert — commitments differ (different values + different random blinding)
        proof1.Commitment.Should().NotBeEquivalentTo(proof2.Commitment);
    }

    [Fact]
    public void GenerateInclusionProof_SameTransaction_ProduceDifferentCommitments()
    {
        // Arrange — same transaction, but blinding factor is random
        var txHash = SHA256.HashData("same-tx"u8.ToArray());
        var root = SHA256.HashData("root"u8.ToArray());

        // Act
        var proof1 = _provider.GenerateInclusionProof(txHash, root, [], "d1");
        var proof2 = _provider.GenerateInclusionProof(txHash, root, [], "d2");

        // Assert — commitments differ due to random blinding (hiding property)
        proof1.Commitment.Should().NotBeEquivalentTo(proof2.Commitment);
    }

    [Fact]
    public void GenerateInclusionProof_NullTransactionHash_ThrowsArgumentNullException()
    {
        var root = SHA256.HashData("root"u8.ToArray());
        var act = () => _provider.GenerateInclusionProof(null!, root, [], "d1");
        act.Should().Throw<ArgumentNullException>();
    }

    [Fact]
    public void GenerateInclusionProof_WrongHashSize_ThrowsArgumentException()
    {
        var badHash = new byte[16]; // Not 32 bytes
        var root = SHA256.HashData("root"u8.ToArray());
        var act = () => _provider.GenerateInclusionProof(badHash, root, [], "d1");
        act.Should().Throw<ArgumentException>().WithMessage("*32 bytes*");
    }

    [Fact]
    public void VerifyInclusionProof_InvalidMerkleRoot_ReturnsInvalid()
    {
        // Arrange
        var txHash = SHA256.HashData("tx"u8.ToArray());
        var root = SHA256.HashData("root"u8.ToArray());
        var proof = _provider.GenerateInclusionProof(txHash, root, [], "d1");

        // Corrupt the Merkle root
        proof.MerkleRoot = new byte[16]; // Wrong size

        // Act
        var result = _provider.VerifyInclusionProof(proof);

        // Assert
        result.IsValid.Should().BeFalse();
    }

    [Fact]
    public void VerifyInclusionProof_CommitmentSize_Is33Bytes()
    {
        // Compressed secp256k1 point = 33 bytes
        var txHash = SHA256.HashData("tx"u8.ToArray());
        var root = SHA256.HashData("root"u8.ToArray());
        var proof = _provider.GenerateInclusionProof(txHash, root, [], "d1");

        proof.Commitment.Should().HaveCount(33);
    }

    [Fact]
    public void VerifyInclusionProof_VerificationKeySize_Is66Bytes()
    {
        // G (33 bytes compressed) + H (33 bytes compressed) = 66 bytes
        var txHash = SHA256.HashData("tx"u8.ToArray());
        var root = SHA256.HashData("root"u8.ToArray());
        var proof = _provider.GenerateInclusionProof(txHash, root, [], "d1");

        proof.VerificationKey.Should().HaveCount(66);
    }
}
