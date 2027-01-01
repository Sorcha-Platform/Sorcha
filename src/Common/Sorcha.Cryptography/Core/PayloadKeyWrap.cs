// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;
using System.Text;
using Sorcha.Cryptography.Models;

namespace Sorcha.Cryptography.Core;

/// <summary>
/// Wrap v2 for a disclosure group's payload key (SEC-016 design §3.3): the ONE definition of how a
/// payload key is wrapped to a recipient's ML-KEM-768 encryption key, and of the context it is bound to.
/// </summary>
/// <remarks>
/// <para><c>KEK = HKDF-SHA256(ss, salt = ∅, info = "sorcha:wrap:v2|" + groupId + "|" + walletAddress)</c>,
/// then XChaCha20-Poly1305 with <c>AAD = groupId ‖ 0x1F ‖ walletAddress</c> (UTF-8; the unit separator
/// makes the concatenation unambiguous, as in <c>EncryptionKeyBinding</c>). A wrapped key is bound to its
/// group and its recipient (research F10): moved to another group, or relabelled under another
/// recipient, it no longer opens. It adds no bytes over v1 (1,160 for a 32-byte key).</para>
/// <para><b>Both strings are exactly what the ledger records</b> — <c>encryptedPayloads[].groupId</c> and
/// <c>wrappedKeys[].walletAddress</c> — never a normalised or re-cased form: readers pass them through
/// verbatim.</para>
/// <para>An absent <c>wrapVersion</c> on a recorded wrap means v1: today's construction (ML-KEM secret
/// used directly as the AEAD key, no context; or a classical wrap), decrypt-only.</para>
/// </remarks>
public static class PayloadKeyWrap
{
    /// <summary>The recorded <c>wrapVersion</c> of a v2 wrap.</summary>
    public const int Version2 = 2;

    /// <summary>The HKDF info prefix of a v2 wrap.</summary>
    public const string InfoPrefix = "sorcha:wrap:v2|";

    /// <summary>
    /// The context a register-invitation payload is wrapped under, in place of a disclosure group id.
    /// A group id is 64 hex characters, so this reserved, non-hex value can never be a group's: an
    /// invitation wrap never opens as a payload-key wrap, nor the reverse.
    /// </summary>
    public const string RegisterInvitationContext = "sorcha:register-invitation";

    /// <summary>Builds the v2 HKDF info for a group and recipient.</summary>
    public static byte[] BuildInfo(string groupId, string walletAddress)
    {
        Validate(groupId, walletAddress);
        return Encoding.UTF8.GetBytes(InfoPrefix + groupId + "|" + walletAddress);
    }

    /// <summary>Builds the v2 associated data for a group and recipient.</summary>
    public static byte[] BuildAssociatedData(string groupId, string walletAddress)
    {
        Validate(groupId, walletAddress);
        var group = Encoding.UTF8.GetBytes(groupId);
        var wallet = Encoding.UTF8.GetBytes(walletAddress);
        var aad = new byte[group.Length + 1 + wallet.Length];
        group.CopyTo(aad, 0);
        aad[group.Length] = 0x1F;
        wallet.CopyTo(aad, group.Length + 1);
        return aad;
    }

    /// <summary>Wraps <paramref name="payloadKey"/> to an ML-KEM-768 public key, v2.</summary>
    public static CryptoResult<byte[]> WrapV2(
        PqcEncapsulationProvider kem, byte[] recipientKemPublicKey, byte[] payloadKey, string groupId, string walletAddress)
    {
        ArgumentNullException.ThrowIfNull(kem);
        return kem.SealWithKem(recipientKemPublicKey, payloadKey,
            BuildInfo(groupId, walletAddress), BuildAssociatedData(groupId, walletAddress));
    }

    /// <summary>Unwraps a v2 wrap with the recipient's ML-KEM-768 private key.</summary>
    public static CryptoResult<byte[]> UnwrapV2(
        PqcEncapsulationProvider kem, byte[] wrapped, byte[] recipientKemPrivateKey, string groupId, string walletAddress)
    {
        ArgumentNullException.ThrowIfNull(kem);
        return kem.OpenWithKem(wrapped, recipientKemPrivateKey,
            BuildInfo(groupId, walletAddress), BuildAssociatedData(groupId, walletAddress));
    }

    private static void Validate(string groupId, string walletAddress)
    {
        if (string.IsNullOrEmpty(groupId))
            throw new ArgumentException("A v2 wrap is bound to its group; the group id is required.", nameof(groupId));
        if (string.IsNullOrEmpty(walletAddress))
            throw new ArgumentException("A v2 wrap is bound to its recipient; the wallet address is required.", nameof(walletAddress));
    }
}
