// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Interfaces;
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
///   <item>An entry without one (every v1 record) answers with the signing key, as before. Whether a
///   register may still wrap to it is PR 9's refusal policy.</item>
/// </list>
/// </remarks>
public static class ParticipantKeyResolver
{
    /// <summary>
    /// The key to wrap to for <paramref name="walletAddress"/>, or <c>null</c> when the record has no
    /// entry for it, the entry does not match <paramref name="algorithm"/>, or its encryption key is
    /// not bound.
    /// </summary>
    /// <param name="cryptoModule">Verifies the binding statement.</param>
    /// <param name="record">The participant's latest published record.</param>
    /// <param name="walletAddress">The requested wallet.</param>
    /// <param name="algorithm">Optional filter; any registry spelling.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static async Task<PublicKeyResolution?> ResolveAsync(
        ICryptoModule cryptoModule,
        PublishedParticipantRecord record,
        string walletAddress,
        string? algorithm,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cryptoModule);
        ArgumentNullException.ThrowIfNull(record);

        var entry = record.Addresses.FirstOrDefault(a =>
            string.Equals(a.WalletAddress, walletAddress, StringComparison.Ordinal));
        if (entry is null)
            return null;

        if (entry.Encryption is { } encryption)
        {
            if (!Matches(algorithm, encryption.Algorithm))
                return null;

            if (!await IsBoundAsync(cryptoModule, entry, encryption, cancellationToken))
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

        if (!Matches(algorithm, entry.Algorithm))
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

    private static async Task<bool> IsBoundAsync(
        ICryptoModule cryptoModule,
        ParticipantAddressInfo entry,
        ParticipantEncryptionInfo encryption,
        CancellationToken cancellationToken)
    {
        try
        {
            var result = await EncryptionKeyBinding.VerifyAsync(
                cryptoModule,
                entry.WalletAddress,
                entry.Algorithm,
                Convert.FromBase64String(entry.PublicKey),
                encryption.Algorithm,
                encryption.KeyVersion,
                Convert.FromBase64String(encryption.PublicKey),
                Convert.FromBase64String(encryption.Binding),
                cancellationToken);
            return result == EncryptionKeyBindingResult.Valid;
        }
        catch (FormatException)
        {
            return false;
        }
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
