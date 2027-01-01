// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Contracts.Models;

/// <summary>
/// Wire contract for <c>GET /api/v1/wallets/{address}/encryption-key</c> (SEC-016): a wallet's active
/// envelope-encryption (KEM) public key and the key-binding statement its signing key made over it,
/// exactly what a v2 participant record publishes. Public material only.
/// </summary>
/// <remarks>
/// The binding was signed once, when the key was derived from the recovery phrase. This contract
/// carries it; no endpoint signs a binding on request.
/// </remarks>
public sealed record WalletEncryptionKeyDto
{
    /// <summary>The wallet (signing) address the key is bound to.</summary>
    public required string WalletAddress { get; init; }

    /// <summary>The KEM algorithm, canonical name (e.g. <c>ML-KEM-768</c>).</summary>
    public required string Algorithm { get; init; }

    /// <summary>The encryption key version.</summary>
    public required int KeyVersion { get; init; }

    /// <summary>The KEM public key, base64.</summary>
    public required string PublicKey { get; init; }

    /// <summary>The wallet's signing algorithm that signed <see cref="Binding"/> (canonical name).</summary>
    public required string SigningAlgorithm { get; init; }

    /// <summary>The wallet's signing public key, base64 (the key that signed <see cref="Binding"/>).</summary>
    public required string SigningPublicKey { get; init; }

    /// <summary>The binding statement: base64 signature over <c>EncryptionKeyBinding.ComputeDigest</c>.</summary>
    public required string Binding { get; init; }
}
