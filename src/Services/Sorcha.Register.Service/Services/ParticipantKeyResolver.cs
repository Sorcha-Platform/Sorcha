// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Utilities;
using Sorcha.ServiceClients.Register.Models;

namespace Sorcha.Register.Service.Services;

/// <summary>
/// Answers "which key do I wrap a disclosure to for this wallet?" from a published participant record
/// (SEC-016 design §3.2). The one place both <c>resolve-public-keys</c> and the single-address
/// <c>public-key</c> route ask it.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item>It answers for the <b>requested</b> wallet's own address entry. It used to answer with the
///   participant's PRIMARY address entry whatever was asked, so a disclosure addressed to a secondary
///   wallet was wrapped to another wallet's key.</item>
///   <item>A v2 entry with an <c>encryption</c> block answers with that <b>encryption</b> key, never the
///   signing key, and only after its key-binding statement verifies here. The validator verified it
///   on admission; this re-check means a record that reached the index any other way (an older node,
///   an index rebuilt from storage) can still never hand out an unbound key. A binding that fails is
///   "no key" (fail closed), never a fall-back to the signing key.</item>
///   <item>An entry without one (every v1 record) answers with the signing key — but only if that key
///   encodes or hashes to the wallet address, for v1 and v2 alike. Whether a register may still wrap
///   to a signing key is PR 9's refusal policy.</item>
/// </list>
/// </remarks>
public static class ParticipantKeyResolver
{
    /// <summary>
    /// The key to wrap to for <paramref name="walletAddress"/>, or <c>null</c> when the record has no
    /// entry for it, the entry's signing key is not the wallet's, the entry matches neither key under
    /// <paramref name="algorithm"/>, or the encryption key asked for is not bound.
    /// </summary>
    /// <param name="record">The participant's latest published record.</param>
    /// <param name="walletAddress">The requested wallet.</param>
    /// <param name="algorithm">
    /// Optional filter, any registry spelling. It matches the entry's encryption key OR its signing key,
    /// deliberately: a caller naming the signing algorithm asked for the signing key. With no filter, a
    /// v2 entry answers with its encryption key.
    /// </param>
    public static PublicKeyResolution? Resolve(
        PublishedParticipantRecord record,
        string walletAddress,
        string? algorithm)
    {
        ArgumentNullException.ThrowIfNull(record);

        var entry = record.Addresses.FirstOrDefault(a =>
            string.Equals(a.WalletAddress, walletAddress, StringComparison.Ordinal));
        if (entry is null)
            return null;

        // Every answer rests on the entry's signing key being THE wallet's (review finding B). A v1
        // record has no other check: without this, a record naming the victim's address with the
        // publisher's own key is last-writer-wins in the index and would be handed to senders.
        if (!EncryptionKeyBinding.SigningKeyMatchesAddress(entry.WalletAddress, entry.Algorithm, DecodeOrNull(entry.PublicKey)))
            return null;

        var wantsEncryption = entry.Encryption is { } enc && Matches(algorithm, enc.Algorithm);
        if (wantsEncryption)
        {
            var encryption = entry.Encryption!;
            if (!IsBound(entry, encryption))
                return null;

            return new PublicKeyResolution
            {
                ParticipantId = record.ParticipantId,
                ParticipantName = record.ParticipantName,
                WalletAddress = entry.WalletAddress,
                PublicKey = encryption.PublicKey,
                Algorithm = AlgorithmRegistry.Resolve(encryption.Algorithm).CanonicalName,
                Status = record.Status,
                KeyVersion = encryption.KeyVersion,
                Binding = encryption.Binding,
                SigningPublicKey = entry.PublicKey,
                SigningAlgorithm = entry.Algorithm,
            };
        }

        // The signing key: asked for by its algorithm, or the only key a v1 entry has.
        var signingAsked = !string.IsNullOrEmpty(algorithm) && Matches(algorithm, entry.Algorithm);
        var v1Default = string.IsNullOrEmpty(algorithm) && entry.Encryption is null;
        if (!signingAsked && !v1Default)
            return null;

        return new PublicKeyResolution
        {
            ParticipantId = record.ParticipantId,
            ParticipantName = record.ParticipantName,
            WalletAddress = entry.WalletAddress,
            PublicKey = entry.PublicKey,
            Algorithm = entry.Algorithm,
            Status = record.Status
        };
    }

    private static bool IsBound(ParticipantAddressInfo entry, ParticipantEncryptionInfo encryption) =>
        EncryptionKeyBinding.Verify(
            entry.WalletAddress,
            entry.Algorithm,
            DecodeOrNull(entry.PublicKey),
            encryption.Algorithm,
            encryption.KeyVersion,
            DecodeOrNull(encryption.PublicKey),
            DecodeOrNull(encryption.Binding)) == EncryptionKeyBindingResult.Valid;

    private static byte[]? DecodeOrNull(string? value)
    {
        if (string.IsNullOrEmpty(value)) return null;
        try { return Convert.FromBase64String(value); }
        catch (FormatException) { return null; }
    }

    private static bool Matches(string? filter, string algorithm)
    {
        if (string.IsNullOrEmpty(filter))
            return true;

        // Registry-normalised, so "ML_KEM_768" finds "ML-KEM-768" and "P-256" finds "NISTP256".
        return AlgorithmRegistry.TryResolve(filter, out var wanted)
            && AlgorithmRegistry.TryResolve(algorithm, out var have)
            && wanted.Network == have.Network;
    }
}
