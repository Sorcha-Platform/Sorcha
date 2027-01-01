// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using Sorcha.Cryptography.Core;

namespace Sorcha.Cryptography.Utilities;

/// <summary>
/// Why an encryption-key binding statement was refused. <see cref="Valid"/> is the only acceptance.
/// </summary>
public enum EncryptionKeyBindingResult
{
    /// <summary>The statement is well-formed and the wallet's signing key signed it.</summary>
    Valid = 0,

    /// <summary>A field is missing or malformed (empty, a separator byte, key version below 1).</summary>
    Malformed,

    /// <summary>The signing algorithm is unknown, cannot sign, is disabled, or has no context-signature mode (NIST P-256).</summary>
    SigningAlgorithmNotAccepted,

    /// <summary>The encryption algorithm is unknown or is not a key-encapsulation-only algorithm.</summary>
    EncryptionAlgorithmNotAccepted,

    /// <summary>The encryption public key is not the length its algorithm requires.</summary>
    EncryptionKeyWrongLength,

    /// <summary>The signing public key does not encode or hash to the wallet address.</summary>
    SigningKeyDoesNotMatchAddress,

    /// <summary>The signature does not verify over the statement with the signing key.</summary>
    SignatureInvalid,
}

/// <summary>
/// The statement that binds a wallet's encryption (KEM) public key to the wallet (SEC-016 design §3.2).
/// </summary>
/// <remarks>
/// <para>
/// <c>digest = SHA-256("sorcha:encryption-key-binding:v1" ␟ walletAddress ␟ algorithm ␟ keyVersion ␟ kemPublicKey)</c>,
/// where ␟ is the single byte <c>0x1F</c> (the convention <c>BlueprintPublicationId</c> uses), text
/// fields are UTF-8, <c>algorithm</c> is the registry's canonical name (so <c>ML_KEM_768</c> and
/// <c>ML-KEM-768</c> give one digest), <c>keyVersion</c> is ASCII decimal, and <c>kemPublicKey</c> is
/// the raw public key bytes. The wallet's signing key signs the 32-byte digest.
/// </para>
/// <para>
/// <b>Why it exists.</b> An encryption key cannot hash to the wallet address, so without a binding,
/// whoever publishes a participant record could substitute their own KEM key and read that wallet's
/// disclosures (research F9's shape, applied to encryption).
/// </para>
/// <para>
/// <b>The address check is what anchors it.</b> A record supplies both the signing public key and the
/// signature, so a signature check alone proves only that SOME key signed. <see cref="VerifyAsync"/>
/// therefore also requires the signing public key to encode (<c>ws1</c>) or hash (<c>ws2</c>) to the
/// wallet address. Without that, an attacker signs their own KEM key with their own signing key and
/// publishes both under the victim's address.
/// </para>
/// <para>
/// <b>The signature is domain-separated by the signature scheme, not only by the preimage.</b> A tag
/// in the preimage alone does not help: the Wallet Service signs arbitrary bytes for trusted services,
/// prehashed or not, with a wallet's primary key, so it would sign this digest (or its preimage) on
/// request. The binding is therefore signed under <see cref="SignatureContext"/> — Ed25519ctx, or a
/// FIPS 204 / 205 context — which that generic path can never produce. NIST P-256 has no such mode and
/// cannot bind (<see cref="CanBind"/>).
/// </para>
/// <para>
/// <b>One producer and one verifier.</b> The Wallet Service produces the statement from the stored
/// slot-110 key at create / restore; the Validator, the Register's participant index and the Blueprint
/// sender verify it. All of them call this type. The <c>v1</c> in the tag is deliberate: a change to
/// the construction bumps it.
/// </para>
/// </remarks>
public static class EncryptionKeyBinding
{
    /// <summary>The domain-separation tag. Bump the suffix only in a change that re-binds every key.</summary>
    public const string DomainTag = "sorcha:encryption-key-binding:v1";

    private const byte FieldSeparator = 0x1F; // ASCII Unit Separator, as BlueprintPublicationId

    /// <summary>
    /// Computes the 32-byte digest the wallet's signing key signs.
    /// </summary>
    /// <param name="walletAddress">The wallet (signing) address the key is bound to.</param>
    /// <param name="encryptionAlgorithm">The KEM algorithm, any registry spelling.</param>
    /// <param name="keyVersion">The encryption key version, 1 or more.</param>
    /// <param name="kemPublicKey">The encryption public key.</param>
    /// <exception cref="ArgumentException">A field is empty, contains the separator byte, or the version is below 1.</exception>
    /// <exception cref="UnknownAlgorithmException">The algorithm is not registered.</exception>
    public static byte[] ComputeDigest(
        string walletAddress, string encryptionAlgorithm, int keyVersion, byte[] kemPublicKey)
        => SHA256.HashData(ComputePreimage(walletAddress, encryptionAlgorithm, keyVersion, kemPublicKey));

    /// <summary>The bytes <see cref="ComputeDigest"/> hashes (tag ␟ address ␟ algorithm ␟ version ␟ key).</summary>
    /// <exception cref="ArgumentException">A field is empty, contains the separator byte, or the version is below 1.</exception>
    /// <exception cref="UnknownAlgorithmException">The algorithm is not registered.</exception>
    public static byte[] ComputePreimage(
        string walletAddress, string encryptionAlgorithm, int keyVersion, byte[] kemPublicKey)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(walletAddress);
        ArgumentException.ThrowIfNullOrWhiteSpace(encryptionAlgorithm);
        ArgumentNullException.ThrowIfNull(kemPublicKey);
        if (kemPublicKey.Length == 0)
            throw new ArgumentException("Encryption public key cannot be empty", nameof(kemPublicKey));
        ArgumentOutOfRangeException.ThrowIfLessThan(keyVersion, 1);
        if (walletAddress.Contains((char)FieldSeparator, StringComparison.Ordinal))
            throw new ArgumentException("Wallet address cannot contain the field separator", nameof(walletAddress));

        var canonicalAlgorithm = AlgorithmRegistry.Resolve(encryptionAlgorithm).CanonicalName;

        using var buffer = new MemoryStream();
        WriteUtf8(buffer, DomainTag);
        buffer.WriteByte(FieldSeparator);
        WriteUtf8(buffer, walletAddress);
        buffer.WriteByte(FieldSeparator);
        WriteUtf8(buffer, canonicalAlgorithm);
        buffer.WriteByte(FieldSeparator);
        WriteUtf8(buffer, keyVersion.ToString(System.Globalization.CultureInfo.InvariantCulture));
        buffer.WriteByte(FieldSeparator);
        buffer.Write(kemPublicKey, 0, kemPublicKey.Length);

        return buffer.ToArray();
    }

    /// <summary>
    /// The signing context every binding signature is made under: the UTF-8 bytes of
    /// <see cref="DomainTag"/>. Ed25519 signs as Ed25519ctx, ML-DSA / SLH-DSA with this FIPS 204 / 205
    /// context (<see cref="ContextSignatures"/>). The platform's generic signing path signs pure
    /// Ed25519 and empty-context ML-DSA / SLH-DSA, so no sign endpoint — prehashed or not, whatever
    /// bytes it is given — can produce a signature that verifies here.
    /// </summary>
    public static ReadOnlySpan<byte> SignatureContext => "sorcha:encryption-key-binding:v1"u8;

    /// <summary>
    /// True when a wallet of this signing algorithm can make a binding statement. NIST P-256 cannot:
    /// ECDSA has no context mode and signs a digest, and a prehashed primary-key signing path exists
    /// for trusted services, so any P-256 "binding" would be forgeable through it. Such a wallet holds
    /// no envelope-encryption key (SEC-016 PR 8 review, finding A).
    /// </summary>
    public static bool CanBind(AlgorithmDescriptor signingAlgorithm)
    {
        ArgumentNullException.ThrowIfNull(signingAlgorithm);
        return (signingAlgorithm.Purpose & AlgorithmPurpose.Sign) != 0
            && ContextSignatures.Supports(signingAlgorithm.Network);
    }

    /// <summary>
    /// Signs the binding statement with the wallet's signing private key, under
    /// <see cref="SignatureContext"/>. The caller owns and zeroes <paramref name="signingPrivateKey"/>.
    /// </summary>
    /// <returns>The signature over <see cref="ComputeDigest"/>.</returns>
    /// <exception cref="ArgumentException">The signing algorithm cannot bind, or the encryption algorithm is not key-encapsulation-only.</exception>
    /// <exception cref="CryptographicException">Signing failed.</exception>
    public static byte[] Sign(
        string walletAddress,
        string signingAlgorithm,
        byte[] signingPrivateKey,
        string encryptionAlgorithm,
        int keyVersion,
        byte[] kemPublicKey)
    {
        ArgumentNullException.ThrowIfNull(signingPrivateKey);

        var signer = AlgorithmRegistry.Resolve(signingAlgorithm);
        if (!CanBind(signer))
            throw new ArgumentException(
                $"'{signer.CanonicalName}' cannot make a binding statement (no context-signature mode).",
                nameof(signingAlgorithm));
        if (!IsKemOnly(AlgorithmRegistry.Resolve(encryptionAlgorithm)))
            throw new ArgumentException(
                $"'{encryptionAlgorithm}' is not a key-encapsulation algorithm; a binding names an encryption key.",
                nameof(encryptionAlgorithm));

        var digest = ComputeDigest(walletAddress, encryptionAlgorithm, keyVersion, kemPublicKey);
        var result = ContextSignatures.Sign(signer.Network, digest, signingPrivateKey, SignatureContext.ToArray());
        if (!result.IsSuccess || result.Value is null)
            throw new CryptographicException($"Signing the encryption-key binding failed: {result.Status}");
        return result.Value;
    }

    /// <summary>
    /// True when <paramref name="signingPublicKey"/> under <paramref name="signingAlgorithm"/> encodes
    /// (ws1) or hashes (ws2) to <paramref name="walletAddress"/>. The anchor for any key a published
    /// record claims for an address; used for signing keys returned to senders, too.
    /// </summary>
    public static bool SigningKeyMatchesAddress(string? walletAddress, string? signingAlgorithm, byte[]? signingPublicKey)
    {
        if (string.IsNullOrWhiteSpace(walletAddress) || signingPublicKey is not { Length: > 0 }
            || !AlgorithmRegistry.TryResolveForSignature(signingAlgorithm, out var signer))
        {
            return false;
        }

        var derived = new WalletUtilities().PublicKeyToWallet(signingPublicKey, (byte)signer.Network);
        return string.Equals(derived, walletAddress, StringComparison.Ordinal);
    }

    /// <summary>
    /// Verifies a binding statement: every field is well-formed, the signing algorithm can bind, the
    /// encryption key is a KEM key of the right length, the signing public key encodes or hashes to
    /// <paramref name="walletAddress"/>, and the signature verifies under <see cref="SignatureContext"/>.
    /// Never throws for a bad statement; returns why.
    /// </summary>
    public static EncryptionKeyBindingResult Verify(
        string? walletAddress,
        string? signingAlgorithm,
        byte[]? signingPublicKey,
        string? encryptionAlgorithm,
        int keyVersion,
        byte[]? kemPublicKey,
        byte[]? signature)
    {
        if (string.IsNullOrWhiteSpace(walletAddress)
            || walletAddress.Contains((char)FieldSeparator, StringComparison.Ordinal)
            || signingPublicKey is not { Length: > 0 }
            || kemPublicKey is not { Length: > 0 }
            || signature is not { Length: > 0 }
            || keyVersion < 1)
        {
            return EncryptionKeyBindingResult.Malformed;
        }

        if (!AlgorithmRegistry.TryResolveForSignature(signingAlgorithm, out var signer) || !CanBind(signer))
            return EncryptionKeyBindingResult.SigningAlgorithmNotAccepted;

        if (!AlgorithmRegistry.TryResolve(encryptionAlgorithm, out var kem)
            || !IsKemOnly(kem)
            || kem.Status == AlgorithmStatus.Disabled)
        {
            return EncryptionKeyBindingResult.EncryptionAlgorithmNotAccepted;
        }

        if (kemPublicKey.Length != kem.PublicKeyBytes)
            return EncryptionKeyBindingResult.EncryptionKeyWrongLength;

        // The anchor: the record supplies the signing key, so it must be THE wallet's key.
        if (!SigningKeyMatchesAddress(walletAddress, signer.CanonicalName, signingPublicKey))
            return EncryptionKeyBindingResult.SigningKeyDoesNotMatchAddress;

        var digest = ComputeDigest(walletAddress, kem.CanonicalName, keyVersion, kemPublicKey);
        return ContextSignatures.Verify(signer.Network, digest, signature, signingPublicKey, SignatureContext.ToArray())
            ? EncryptionKeyBindingResult.Valid
            : EncryptionKeyBindingResult.SignatureInvalid;
    }

    /// <summary>
    /// True when an algorithm is a key-encapsulation algorithm that cannot sign (ML-KEM-768). Ed25519,
    /// P-256 and RSA carry the legacy encryption purpose too, but a binding never names them: their
    /// "encryption key" IS the signing key, which the address already binds.
    /// </summary>
    public static bool IsKemOnly(AlgorithmDescriptor descriptor)
    {
        ArgumentNullException.ThrowIfNull(descriptor);
        return (descriptor.Purpose & AlgorithmPurpose.KeyEncapsulation) != 0
            && (descriptor.Purpose & AlgorithmPurpose.Sign) == 0;
    }

    private static void WriteUtf8(Stream target, string value)
    {
        var bytes = Encoding.UTF8.GetBytes(value);
        target.Write(bytes, 0, bytes.Length);
    }
}
