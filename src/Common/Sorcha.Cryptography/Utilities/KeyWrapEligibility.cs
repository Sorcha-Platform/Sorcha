// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// SEC-016 PR 9 (design §3.4): the ONE place that decides whether a key may be wrapped to a
/// recipient's key, and words the refusal. Every sender that wraps a key to a wallet (the action
/// pipeline's senders, register invitations) asks here, so the rule and its message cannot drift.
/// </summary>
/// <remarks>
/// <para><b>The rule.</b> A new wrap is made to a key-encapsulation key (ML-KEM-768). A classical key
/// (Ed25519 via X25519, P-256 via ECIES) is wrapped to only when the caller's policy allows it
/// (<c>CryptoPolicy.AllowClassicalKeyWrap</c> on a register). Anything else is refused. No case falls
/// through to plaintext.</para>
/// <para><b>P-256.</b> A NIST P-256 wallet holds no envelope-encryption key, because ECDSA has no
/// context-signature mode and its key binding would be forgeable (see
/// <see cref="EncryptionKeyBinding.CanBind"/>). Whether P-256 wallets should receive PQC-wrapped data
/// is pending a decision; if that changes, it changes in <see cref="EncryptionKeyBinding.CanBind"/> and
/// in <see cref="P256HasNoEnvelopeKey"/> here, and nowhere else.</para>
/// </remarks>
public static class KeyWrapEligibility
{
    /// <summary>
    /// Returns null when a key may be wrapped to <paramref name="recipientKeyAlgorithm"/>, otherwise
    /// the reason it may not, naming <paramref name="walletAddress"/>.
    /// </summary>
    /// <param name="walletAddress">The recipient wallet.</param>
    /// <param name="recipientKeyAlgorithm">The algorithm of the key a wrap would be made to (any registry spelling).</param>
    /// <param name="allowClassicalKeyWrap">Whether the caller's policy admits classical key wrapping.</param>
    public static string? RefusalFor(string walletAddress, string recipientKeyAlgorithm, bool allowClassicalKeyWrap)
    {
        if (!AlgorithmRegistry.TryResolve(recipientKeyAlgorithm, out var descriptor))
            return $"{walletAddress}: its key algorithm '{recipientKeyAlgorithm}' is unknown";

        if (EncryptionKeyBinding.IsKemOnly(descriptor))
            return null;

        if ((descriptor.Purpose & AlgorithmPurpose.KeyEncapsulation) == 0)
            return $"{walletAddress}: its key ({descriptor.CanonicalName}) is a signature key and cannot wrap anything";

        if (allowClassicalKeyWrap)
            return null;

        return descriptor.Network == Enums.WalletNetworks.NISTP256
            ? P256HasNoEnvelopeKey(walletAddress)
            : $"{walletAddress} has no bound {PostQuantumAlgorithm} encryption key (only a classical "
              + $"{descriptor.CanonicalName} key resolves), and this register does not allow classical key wrapping. "
              + "Publish a participant record that carries the wallet's encryption key";
    }

    /// <summary>
    /// The reason a wallet that holds no envelope-encryption key cannot be wrapped to with the
    /// post-quantum construction. <paramref name="walletSigningAlgorithm"/> picks the wording.
    /// </summary>
    public static string NoEnvelopeKey(string walletAddress, string? walletSigningAlgorithm)
    {
        if (AlgorithmRegistry.TryResolve(walletSigningAlgorithm, out var descriptor)
            && descriptor.Network == Enums.WalletNetworks.NISTP256)
        {
            return P256HasNoEnvelopeKey(walletAddress);
        }

        return $"{walletAddress} holds no {PostQuantumAlgorithm} envelope-encryption key (a KMS-resident wallet, or "
            + "one created before SEC-016, has none; restoring it from its recovery phrase derives one)";
    }

    /// <summary>The refusal for a NIST P-256 recipient. See the remarks on <see cref="KeyWrapEligibility"/>.</summary>
    public static string P256HasNoEnvelopeKey(string walletAddress) =>
        $"{walletAddress} is a NIST P-256 wallet. P-256 wallets hold no {PostQuantumAlgorithm} envelope-encryption "
        + "key (ECDSA cannot make the key-binding signature), so nothing can be wrapped to them post-quantum. "
        + "Use an Ed25519 or ML-DSA wallet for this recipient";

    private const string PostQuantumAlgorithm = "ML-KEM-768";
}
