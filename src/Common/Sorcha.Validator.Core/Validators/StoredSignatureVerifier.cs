// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Cryptography;
using System.Text;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;

namespace Sorcha.Validator.Core.Validators;

/// <summary>What re-verifying a stored document from its own data established.</summary>
public enum StoredSignatureVerdict
{
    /// <summary>Every signature verified, and the sender's key is bound to the sender: it encodes or
    /// hashes to the sender's wallet address, or the sender IS that key.</summary>
    Verified,

    /// <summary>Every signature verified, but the sender is a label, not an address or a key
    /// (<c>"genesis-ceremony"</c>, <c>"system"</c>). Who signed is known; that they are the sender is not
    /// something the document can prove.</summary>
    VerifiedNotAddressAnchored,

    /// <summary>The document does not carry enough to verify it. Never a pass.</summary>
    Unverifiable,

    /// <summary>The document is self-contradictory or a signature does not verify.</summary>
    Invalid,
}

/// <summary>The result of <see cref="StoredSignatureVerifier"/>.</summary>
/// <param name="Verdict">What was established.</param>
/// <param name="Code">The refusal code for <see cref="StoredSignatureVerdict.Invalid"/>; null otherwise.</param>
/// <param name="Reason">Why, for an operator.</param>
/// <param name="Algorithm">The canonical algorithm the sender's signature verified under, when it did.</param>
/// <param name="PublicKey">The key the sender's signature verified under, when it did.</param>
public sealed record StoredSignatureResult(
    StoredSignatureVerdict Verdict,
    string? Code,
    string Reason,
    string? Algorithm = null,
    byte[]? PublicKey = null)
{
    /// <summary>True for <see cref="StoredSignatureVerdict.Invalid"/>: the document must be refused.</summary>
    public bool IsRefusal => Verdict == StoredSignatureVerdict.Invalid;

    internal static StoredSignatureResult Invalid(string code, string reason) =>
        new(StoredSignatureVerdict.Invalid, code, reason);

    internal static StoredSignatureResult Unverifiable(string reason) =>
        new(StoredSignatureVerdict.Unverifiable, null, reason);
}

/// <summary>
/// Re-verifies a stored <see cref="TransactionModel"/> or <see cref="DocketHeader"/> from its own data
/// (SEC-016, research F1): what a reviewer with a copy of the register can check without asking
/// anyone.
/// </summary>
/// <remarks>
/// <para>
/// <b>Two shapes.</b> A document sealed since SEC-016 PR 10 carries <see cref="TransactionModel.Signatures"/>
/// — algorithm, public key and signature per signer. An older one carries only the legacy
/// <see cref="TransactionModel.Signature"/>; for a <c>ws1</c> sender the algorithm is the address's
/// network byte and the key is the address's payload. Signature length is never used (P-256 and
/// Ed25519 signatures are both 64 bytes). A legacy <c>ws2</c> document cannot be verified — its
/// address is a hash of the key — and neither can a legacy P-256 <c>ws1</c> document, whose address
/// exceeds Bech32's 90-character decode limit; both are reported <see cref="StoredSignatureVerdict.Unverifiable"/>.
/// </para>
/// <para>
/// <b>Signed data.</b> <c>SHA-256(UTF-8("{TxId}:{PayloadHash}"))</c>, the payload hash being
/// <c>Payloads[0].Hash</c> — exactly what the Validator verifies on submission. A docket's proposer
/// signs the raw bytes of its hex <see cref="DocketHeader.Hash"/>.
/// </para>
/// <para>
/// Not a consensus rule. It decides nothing about authority (roster membership, governance rights):
/// callers layer those on top.
/// </para>
/// </remarks>
public sealed class StoredSignatureVerifier
{
    /// <summary>The algorithm is not an enabled signing algorithm.</summary>
    public const string UnsupportedAlgorithmCode = "VAL_SIG_001";

    /// <summary>A signature does not verify.</summary>
    public const string InvalidSignatureCode = "VAL_SIG_002";

    /// <summary>A key, signature or payload hash is missing or not decodable.</summary>
    public const string MalformedCode = "VAL_SIG_003";

    /// <summary>The sender's key does not encode or hash to the sender's address.</summary>
    public const string SenderNotAnchoredCode = "VAL_SIG_004";

    /// <summary><c>Signatures[]</c> and the legacy <c>Signature</c> disagree, or <c>Signatures[]</c> is empty.</summary>
    public const string DisagreementCode = "VAL_SIG_005";

    private static readonly WalletUtilities Addresses = new();
    private readonly ICryptoModule _crypto;

    /// <summary>Creates the verifier.</summary>
    public StoredSignatureVerifier(ICryptoModule crypto)
    {
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
    }

    /// <summary>
    /// The structural rule alone, with no cryptography: a document that carries
    /// <see cref="TransactionModel.Signatures"/> must carry at least one entry, and entry 0 must be the
    /// same bytes as the legacy <see cref="TransactionModel.Signature"/>. Null when the rule holds or the
    /// document is legacy-shaped.
    /// </summary>
    public static StoredSignatureResult? CheckAgreement(TransactionModel transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Signatures is null)
            return null;

        if (transaction.Signatures.Count == 0)
            return StoredSignatureResult.Invalid(DisagreementCode, "signatures[] is present but empty");

        if (!TryDecode(transaction.Signatures[0].Signature, out var first)
            || !TryDecode(transaction.Signature, out var legacy)
            || first.Length == 0
            || !CryptographicOperations.FixedTimeEquals(first, legacy))
        {
            return StoredSignatureResult.Invalid(DisagreementCode,
                "signatures[0].signature does not carry the same bytes as the legacy signature");
        }

        return null;
    }

    /// <summary>Re-verifies a stored transaction from its own data.</summary>
    /// <param name="transaction">The stored transaction.</param>
    /// <param name="historical">
    /// True to judge HISTORY: an algorithm that can sign is accepted whatever its current status
    /// (<c>LegacyVerifyOnly</c> semantics), because a document is judged by the policy in force when it
    /// was sealed, not today's. False (the default) applies today's policy — the rule the Validator
    /// applies to a new submission.
    /// </param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<StoredSignatureResult> VerifyTransactionAsync(
        TransactionModel transaction, bool historical = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(transaction);

        var payloadHash = transaction.Payloads is { Length: > 0 } ? transaction.Payloads[0].Hash : null;

        if (transaction.Signatures is null)
            return await VerifyLegacyAsync(transaction, payloadHash, historical, cancellationToken);

        if (CheckAgreement(transaction) is { } disagreement)
            return disagreement;

        if (string.IsNullOrWhiteSpace(payloadHash) || string.IsNullOrWhiteSpace(transaction.TxId))
            return StoredSignatureResult.Invalid(MalformedCode, "the transaction id or payload hash is missing");

        var digest = SignedDigest(transaction.TxId, payloadHash);
        StoredSignatureResult? sender = null;

        for (var i = 0; i < transaction.Signatures.Count; i++)
        {
            var entry = transaction.Signatures[i];
            if (!TryResolveSigner(entry.Algorithm, historical, out var descriptor))
            {
                return StoredSignatureResult.Invalid(UnsupportedAlgorithmCode,
                    $"signatures[{i}]: '{entry.Algorithm}' is not an enabled signing algorithm");
            }

            if (!TryDecode(entry.PublicKey, out var publicKey) || publicKey.Length == 0
                || !TryDecode(entry.Signature, out var signature) || signature.Length == 0)
            {
                return StoredSignatureResult.Invalid(MalformedCode, $"signatures[{i}]: key or signature is not decodable");
            }

            var status = await _crypto.VerifyAsync(signature, digest, (byte)descriptor.Network, publicKey, cancellationToken);
            if (status != CryptoStatus.Success)
            {
                return StoredSignatureResult.Invalid(InvalidSignatureCode,
                    $"signatures[{i}] does not verify under {descriptor.CanonicalName}");
            }

            if (i == 0)
                sender = Anchor(transaction.SenderWallet, descriptor, publicKey, entry.PublicKey);
        }

        return sender!;
    }

    /// <summary>
    /// Re-verifies a stored docket's proposer signature over its hash. Authority (is this key on the
    /// roster?) is the caller's question.
    /// </summary>
    public async Task<StoredSignatureResult> VerifyProposerAsync(
        DocketHeader docket, bool historical = false, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(docket);

        if (docket.ProposerSignature is not { } proposer)
            return StoredSignatureResult.Unverifiable("the docket carries no proposer signature (sealed before SEC-016 PR 10)");

        if (!TryResolveSigner(proposer.Algorithm, historical, out var descriptor))
        {
            return StoredSignatureResult.Invalid(UnsupportedAlgorithmCode,
                $"proposerSignature: '{proposer.Algorithm}' is not an enabled signing algorithm");
        }

        byte[] hash;
        try
        {
            hash = Convert.FromHexString(docket.Hash);
        }
        catch (FormatException)
        {
            return StoredSignatureResult.Invalid(MalformedCode, "the docket hash is not hex");
        }

        if (!TryDecode(proposer.PublicKey, out var publicKey) || publicKey.Length == 0
            || !TryDecode(proposer.Signature, out var signature) || signature.Length == 0)
        {
            return StoredSignatureResult.Invalid(MalformedCode, "proposerSignature: key or signature is not decodable");
        }

        var status = await _crypto.VerifyAsync(signature, hash, (byte)descriptor.Network, publicKey, cancellationToken);
        return status == CryptoStatus.Success
            ? new StoredSignatureResult(StoredSignatureVerdict.Verified, null,
                "the proposer signature verifies over the docket hash", descriptor.CanonicalName, publicKey)
            : StoredSignatureResult.Invalid(InvalidSignatureCode,
                $"proposerSignature does not verify under {descriptor.CanonicalName}");
    }

    private async Task<StoredSignatureResult> VerifyLegacyAsync(
        TransactionModel transaction, string? payloadHash, bool historical, CancellationToken cancellationToken)
    {
        var sender = transaction.SenderWallet;

        if (sender.StartsWith("ws2", StringComparison.OrdinalIgnoreCase))
        {
            return StoredSignatureResult.Unverifiable(
                "legacy document with a ws2 (post-quantum) sender: the address is a hash of the key and no key was persisted");
        }

        if (!sender.StartsWith("ws1", StringComparison.OrdinalIgnoreCase))
        {
            return StoredSignatureResult.Unverifiable(
                "legacy document whose sender is not a wallet address: no algorithm or key was persisted");
        }

        if (Addresses.WalletToPublicKey(sender) is not { } decoded)
        {
            return StoredSignatureResult.Unverifiable(
                "legacy ws1 sender could not be decoded (a P-256 ws1 address exceeds Bech32's 90-character limit)");
        }

        // The algorithm comes from the address's network byte, never from the signature length.
        AlgorithmDescriptor? descriptor = null;
        try
        {
            var byNetwork = AlgorithmRegistry.Resolve((WalletNetworks)decoded.Network);
            TryResolveSigner(byNetwork.CanonicalName, historical, out descriptor);
        }
        catch (UnknownAlgorithmException)
        {
        }

        if (descriptor is null)
        {
            return StoredSignatureResult.Invalid(UnsupportedAlgorithmCode,
                $"legacy ws1 sender names network byte 0x{decoded.Network:x2}, which is not an enabled signing algorithm");
        }

        if (string.IsNullOrWhiteSpace(payloadHash) || string.IsNullOrWhiteSpace(transaction.TxId)
            || !TryDecode(transaction.Signature, out var signature) || signature.Length == 0)
        {
            return StoredSignatureResult.Invalid(MalformedCode, "the transaction id, payload hash or signature is missing");
        }

        var status = await _crypto.VerifyAsync(
            signature, SignedDigest(transaction.TxId, payloadHash), (byte)descriptor.Network, decoded.PublicKey, cancellationToken);

        return status == CryptoStatus.Success
            ? new StoredSignatureResult(StoredSignatureVerdict.Verified, null,
                "legacy signature verifies under the key and algorithm the ws1 address encodes",
                descriptor.CanonicalName, decoded.PublicKey)
            : StoredSignatureResult.Invalid(InvalidSignatureCode,
                $"legacy signature does not verify under the {descriptor.CanonicalName} key the ws1 sender encodes");
    }

    private static StoredSignatureResult Anchor(
        string senderWallet, AlgorithmDescriptor descriptor, byte[] publicKey, string encodedPublicKey)
    {
        if (senderWallet.StartsWith("ws1", StringComparison.OrdinalIgnoreCase)
            || senderWallet.StartsWith("ws2", StringComparison.OrdinalIgnoreCase))
        {
            return EncryptionKeyBinding.SigningKeyMatchesAddress(senderWallet, descriptor.CanonicalName, publicKey)
                ? new StoredSignatureResult(StoredSignatureVerdict.Verified, null,
                    "verifies, and the key encodes or hashes to the sender address", descriptor.CanonicalName, publicKey)
                : StoredSignatureResult.Invalid(SenderNotAnchoredCode,
                    $"the sender's key does not encode or hash to the sender address {senderWallet}");
        }

        // A purpose-key producer records no address: the sender is the (derived) key itself.
        if (TryDecode(senderWallet, out var senderKey) && senderKey.Length > 0
            && CryptographicOperations.FixedTimeEquals(senderKey, publicKey))
        {
            return new StoredSignatureResult(StoredSignatureVerdict.Verified, null,
                "verifies, and the sender is the signing key", descriptor.CanonicalName, publicKey);
        }

        return new StoredSignatureResult(StoredSignatureVerdict.VerifiedNotAddressAnchored, null,
            $"verifies, but the sender '{senderWallet}' is not an address or a key", descriptor.CanonicalName, publicKey);
    }

    /// <summary>
    /// Today's policy (an ENABLED signing algorithm) for a new document; any algorithm that can sign for
    /// history, so disabling an algorithm later never turns sealed history into a refusal.
    /// </summary>
    private static bool TryResolveSigner(string? name, bool historical, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out AlgorithmDescriptor? descriptor)
    {
        if (!historical)
            return AlgorithmRegistry.TryResolveForSignature(name, out descriptor);

        if (AlgorithmRegistry.TryResolve(name, out descriptor) && (descriptor.Purpose & AlgorithmPurpose.Sign) != 0)
            return true;

        descriptor = null;
        return false;
    }

    private static byte[] SignedDigest(string txId, string payloadHash) =>
        SHA256.HashData(Encoding.UTF8.GetBytes($"{txId}:{payloadHash}"));

    private static bool TryDecode(string? encoded, out byte[] bytes)
    {
        bytes = [];
        if (string.IsNullOrEmpty(encoded))
            return true;

        try
        {
            bytes = encoded.Contains('+') || encoded.Contains('/') || encoded.Contains('=')
                ? Convert.FromBase64String(encoded)
                : Base64Url.DecodeFromChars(encoded);
            return true;
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
