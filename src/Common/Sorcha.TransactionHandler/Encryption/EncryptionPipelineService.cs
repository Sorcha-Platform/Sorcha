// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Sorcha.Cryptography.Core;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Models;
using Sorcha.TransactionHandler.Encryption.Models;

namespace Sorcha.TransactionHandler.Encryption;

/// <summary>
/// Orchestrates envelope encryption of disclosed payloads for action transactions.
/// For each disclosure group, encrypts the payload with a symmetric key (XChaCha20-Poly1305),
/// then wraps that key per recipient using their asymmetric public key.
/// </summary>
/// <remarks>
/// FR-002: Envelope encryption pattern (symmetric encrypt data, asymmetric wrap key per recipient).
/// FR-023: Cryptographic failures are atomic — if any key wrap fails, the entire operation fails.
/// </remarks>
public sealed class EncryptionPipelineService : IEncryptionPipelineService
{
    private static readonly ActivitySource ActivitySource = new("Sorcha.Encryption.Pipeline");

    private readonly ISymmetricCrypto _symmetricCrypto;
    private readonly ICryptoModule _cryptoModule;
    private readonly PqcEncapsulationProvider _kem = new();
    private readonly ILogger<EncryptionPipelineService> _logger;

    /// <summary>
    /// XChaCha20-Poly1305 overhead: 24-byte nonce + 16-byte Poly1305 tag.
    /// </summary>
    private const int XChaCha20Overhead = 40;

    /// <summary>
    /// Per-group metadata overhead estimate for JSON field names, base64 encoding inflation, etc.
    /// </summary>
    private const int MetadataOverheadPerGroup = 200;

    private static readonly JsonSerializerOptions CompactJsonOptions = new()
    {
        WriteIndented = false
    };

    /// <summary>
    /// Initializes a new instance of the <see cref="EncryptionPipelineService"/> class.
    /// </summary>
    /// <param name="symmetricCrypto">Symmetric encryption provider.</param>
    /// <param name="cryptoModule">Asymmetric encryption provider for key wrapping.</param>
    /// <param name="logger">Logger instance.</param>
    public EncryptionPipelineService(
        ISymmetricCrypto symmetricCrypto,
        ICryptoModule cryptoModule,
        ILogger<EncryptionPipelineService> logger)
    {
        _symmetricCrypto = symmetricCrypto ?? throw new ArgumentNullException(nameof(symmetricCrypto));
        _cryptoModule = cryptoModule ?? throw new ArgumentNullException(nameof(cryptoModule));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public async Task<EncryptionResult> EncryptDisclosedPayloadsAsync(
        DisclosureGroup[] disclosureGroups,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();

        // T025: Empty payload handling — bypass encryption entirely
        if (disclosureGroups is null || disclosureGroups.Length == 0)
        {
            _logger.LogDebug("No disclosure groups provided; bypassing encryption");
            return EncryptionResult.Succeeded([]);
        }

        // Filter out groups with empty payloads
        var nonEmptyGroups = disclosureGroups
            .Where(g => g.FilteredPayload.Count > 0)
            .ToArray();

        if (nonEmptyGroups.Length == 0)
        {
            _logger.LogDebug("All disclosure groups have empty payloads; bypassing encryption");
            return EncryptionResult.Succeeded([]);
        }

        _logger.LogInformation(
            "Encrypting {GroupCount} disclosure groups for {TotalRecipients} total recipients",
            nonEmptyGroups.Length,
            nonEmptyGroups.Sum(g => g.Recipients.Length));

        using var activity = ActivitySource.StartActivity("EncryptDisclosedPayloads");
        activity?.SetTag("encryption.group_count", nonEmptyGroups.Length);
        activity?.SetTag("encryption.total_recipients", nonEmptyGroups.Sum(g => g.Recipients.Length));

        var encryptedGroups = new List<EncryptedPayloadGroup>(nonEmptyGroups.Length);
        var allRecipientProgress = new List<RecipientProgress>();

        foreach (var group in nonEmptyGroups)
        {
            cancellationToken.ThrowIfCancellationRequested();

            var groupResult = await EncryptGroupAsync(group, cancellationToken);

            // Collect per-recipient progress from this group
            allRecipientProgress.AddRange(groupResult.RecipientProgressEntries);

            if (!groupResult.Success)
            {
                // T026: Atomic failure — if any group fails, the entire operation fails
                activity?.SetTag("encryption.error", groupResult.Error);
                activity?.SetStatus(ActivityStatusCode.Error, groupResult.Error);
                _logger.LogError(
                    "Encryption failed for group {GroupId}: {Error}",
                    group.GroupId, groupResult.Error);
                return new EncryptionResult
                {
                    Success = false,
                    Error = groupResult.Error,
                    FailedRecipient = groupResult.FailedRecipient,
                    RecipientProgressEntries = allRecipientProgress.ToArray()
                };
            }

            encryptedGroups.Add(groupResult.Groups[0]);
        }

        activity?.SetStatus(ActivityStatusCode.Ok);
        _logger.LogInformation(
            "Successfully encrypted {GroupCount} disclosure groups",
            encryptedGroups.Count);

        return new EncryptionResult
        {
            Success = true,
            Groups = encryptedGroups.ToArray(),
            RecipientProgressEntries = allRecipientProgress.ToArray()
        };
    }

    /// <inheritdoc />
    public long EstimateEncryptedSize(DisclosureGroup[] disclosureGroups)
    {
        if (disclosureGroups is null || disclosureGroups.Length == 0)
        {
            return 0;
        }

        long totalSize = 0;

        foreach (var group in disclosureGroups)
        {
            if (group.FilteredPayload.Count == 0)
            {
                continue;
            }

            // Serialize to estimate plaintext size
            var plaintextBytes = JsonSerializer.SerializeToUtf8Bytes(
                group.FilteredPayload, CompactJsonOptions);
            var plaintextSize = plaintextBytes.Length;

            // Ciphertext = plaintext + XChaCha20-Poly1305 overhead (24 nonce + 16 tag)
            var ciphertextSize = plaintextSize + XChaCha20Overhead;

            // Wrapped key overhead per recipient
            long wrappedKeyTotal = 0;
            foreach (var recipient in group.Recipients)
            {
                wrappedKeyTotal += GetWrappedKeyOverhead(recipient.Algorithm);
            }

            // Total for this group: ciphertext + wrapped keys + metadata
            totalSize += ciphertextSize + wrappedKeyTotal + MetadataOverheadPerGroup;
        }

        return totalSize;
    }

    /// <summary>
    /// Encrypts a single disclosure group's payload and wraps the symmetric key for each recipient.
    /// </summary>
    private async Task<EncryptionResult> EncryptGroupAsync(
        DisclosureGroup group,
        CancellationToken cancellationToken)
    {
        using var groupActivity = ActivitySource.StartActivity("EncryptGroup");
        groupActivity?.SetTag("encryption.group_id", group.GroupId);
        groupActivity?.SetTag("encryption.recipient_count", group.Recipients.Length);

        // Step 1: Serialize filtered payload to JSON bytes
        var plaintextBytes = JsonSerializer.SerializeToUtf8Bytes(
            group.FilteredPayload, CompactJsonOptions);

        _logger.LogDebug(
            "Group {GroupId}: serialized payload is {Size} bytes for {RecipientCount} recipients",
            group.GroupId, plaintextBytes.Length, group.Recipients.Length);
        groupActivity?.SetTag("encryption.plaintext_bytes", plaintextBytes.Length);

        // Step 2: Symmetric encryption (generate random key + encrypt)
        var symResult = await _symmetricCrypto.EncryptAsync(
            plaintextBytes,
            EncryptionType.XCHACHA20_POLY1305,
            cancellationToken: cancellationToken);

        if (!symResult.IsSuccess)
        {
            return EncryptionResult.Failed(
                $"Symmetric encryption failed for group {group.GroupId}: {symResult.ErrorMessage}");
        }

        using var ciphertext = symResult.Value!;
        var symmetricKey = ciphertext.Key;

        // Step 3: Wrap symmetric key for each recipient, tracking per-recipient progress
        var wrappedKeys = new List<WrappedKey>(group.Recipients.Length);
        var recipientProgress = new List<RecipientProgress>(group.Recipients.Length);

        foreach (var recipient in group.Recipients)
        {
            cancellationToken.ThrowIfCancellationRequested();

            // SEC-016 design §3.3: an ML-KEM-768 recipient gets a v2 wrap, bound to this group and this
            // recipient. Any other algorithm is a v1 wrap, byte-for-byte as before; whether one may be
            // made at all is the sender's policy decision (ActionExecutionService), not this pipeline's.
            int? wrapVersion = null;
            int? keyVersion = null;
            CryptoResult<byte[]> wrapResult;
            if (recipient.Algorithm == WalletNetworks.ML_KEM_768)
            {
                wrapResult = PayloadKeyWrap.WrapV2(
                    _kem, recipient.PublicKey, symmetricKey, group.GroupId, recipient.WalletAddress);
                wrapVersion = PayloadKeyWrap.Version2;
                keyVersion = recipient.KeyVersion;
            }
            else
            {
                wrapResult = await _cryptoModule.EncryptAsync(
                    symmetricKey,
                    (byte)recipient.Algorithm,
                    recipient.PublicKey,
                    cancellationToken);
            }

            if (!wrapResult.IsSuccess)
            {
                // T026: Fail entire operation on any key wrapping failure
                _logger.LogError(
                    "Key wrapping failed for recipient {Wallet} (algorithm {Algorithm}): {Error}",
                    recipient.WalletAddress, recipient.Algorithm, wrapResult.ErrorMessage);

                recipientProgress.Add(new RecipientProgress
                {
                    WalletAddress = recipient.WalletAddress,
                    DisplayName = recipient.DisplayName,
                    DisclosedFields = group.DisclosedFields,
                    GroupId = group.GroupId,
                    Status = RecipientProgressStatus.Failed,
                    ErrorMessage = wrapResult.ErrorMessage
                });

                return new EncryptionResult
                {
                    Success = false,
                    Error = $"Key wrapping failed for recipient {recipient.WalletAddress}: {wrapResult.ErrorMessage}",
                    FailedRecipient = recipient.WalletAddress,
                    RecipientProgressEntries = recipientProgress.ToArray()
                };
            }

            wrappedKeys.Add(new WrappedKey
            {
                WalletAddress = recipient.WalletAddress,
                EncryptedKey = wrapResult.Value!,
                Algorithm = recipient.Algorithm,
                WrapVersion = wrapVersion,
                KeyVersion = keyVersion
            });

            recipientProgress.Add(new RecipientProgress
            {
                WalletAddress = recipient.WalletAddress,
                DisplayName = recipient.DisplayName,
                DisclosedFields = group.DisclosedFields,
                GroupId = group.GroupId,
                Status = RecipientProgressStatus.Secured
            });
        }

        // Step 4: Assemble encrypted payload group
        // Clone Data and IV because SymmetricCiphertext.Dispose() will zeroize them
        var encryptedGroup = new EncryptedPayloadGroup
        {
            GroupId = group.GroupId,
            Ciphertext = (byte[])ciphertext.Data.Clone(),
            Nonce = (byte[])ciphertext.IV.Clone(),
            EncryptionAlgorithm = EncryptionType.XCHACHA20_POLY1305,
            WrappedKeys = wrappedKeys.ToArray()
        };

        return new EncryptionResult
        {
            Success = true,
            Groups = [encryptedGroup],
            RecipientProgressEntries = recipientProgress.ToArray()
        };
    }

    /// <inheritdoc />
    public (bool WithinLimit, long EstimatedBytes, long LimitBytes) CheckSizeLimit(
        DisclosureGroup[] disclosureGroups, long maxTransactionSizeBytes = 4 * 1024 * 1024)
    {
        var estimated = EstimateEncryptedSize(disclosureGroups);
        return (estimated <= maxTransactionSizeBytes, estimated, maxTransactionSizeBytes);
    }

    /// <summary>
    /// Returns the estimated wrapped key size in bytes for a given algorithm.
    /// </summary>
    private static long GetWrappedKeyOverhead(WalletNetworks algorithm) => algorithm switch
    {
        WalletNetworks.ED25519 => 80,
        WalletNetworks.NISTP256 => 112,
        WalletNetworks.RSA4096 => 512,
        WalletNetworks.ML_KEM_768 => 1120,
        _ => 128 // conservative default for unknown algorithms
    };
}
