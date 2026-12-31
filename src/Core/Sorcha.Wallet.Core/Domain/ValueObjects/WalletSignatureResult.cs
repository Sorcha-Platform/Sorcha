// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

namespace Sorcha.Wallet.Core.Domain.ValueObjects;

/// <summary>
/// The result of signing with a wallet: the signature, the public key that verifies it, and the
/// algorithm that produced it (SEC-016 F4).
/// </summary>
/// <param name="Signature">Raw signature bytes.</param>
/// <param name="PublicKey">The verifying public key: the primary key, or the derived key when a
/// derivation path was used.</param>
/// <param name="Algorithm">The canonical registry name of the algorithm that signed
/// (<c>AlgorithmRegistry</c>), for example <c>"ED25519"</c>, <c>"NISTP256"</c>, <c>"ML-DSA-65"</c>.</param>
public sealed record WalletSignatureResult(byte[] Signature, byte[] PublicKey, string Algorithm);
