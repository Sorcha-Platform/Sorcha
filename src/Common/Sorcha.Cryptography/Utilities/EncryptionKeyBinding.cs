// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;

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

    /// <summary>The signing algorithm is unknown, cannot sign, or is disabled.</summary>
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

        return SHA256.HashData(buffer.ToArray());
    }

    /// <summary>
    /// Signs the binding statement with the wallet's signing private key. The caller owns and zeroes
    /// <paramref name="signingPrivateKey"/>.
    /// </summary>
    /// <returns>The signature over <see cref="ComputeDigest"/>.</returns>
    /// <exception cref="AlgorithmPurposeMismatchException">The signing algorithm cannot sign.</exception>
    /// <exception cref="ArgumentException">The encryption algorithm is not key-encapsulation-only.</exception>
    /// <exception cref="CryptographicException">Signing failed.</exception>
    public static async Task<byte[]> SignAsync(
        ICryptoModule cryptoModule,
        string walletAddress,
        string signingAlgorithm,
        byte[] signingPrivateKey,
        string encryptionAlgorithm,
        int keyVersion,
        byte[] kemPublicKey,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cryptoModule);
        ArgumentNullException.ThrowIfNull(signingPrivateKey);

        var signer = AlgorithmRegistry.RequirePurpose(AlgorithmRegistry.Resolve(signingAlgorithm), AlgorithmPurpose.Sign);
        if (!IsKemOnly(AlgorithmRegistry.Resolve(encryptionAlgorithm)))
            throw new ArgumentException(
                $"'{encryptionAlgorithm}' is not a key-encapsulation algorithm; a binding names an encryption key.",
                nameof(encryptionAlgorithm));

        var digest = ComputeDigest(walletAddress, encryptionAlgorithm, keyVersion, kemPublicKey);
        var result = await cryptoModule.SignAsync(digest, (byte)signer.Network, signingPrivateKey, cancellationToken);
        if (!result.IsSuccess || result.Value is null)
            throw new CryptographicException($"Signing the encryption-key binding failed: {result.Status}");
        return result.Value;
    }

    /// <summary>
    /// Verifies a binding statement: every field is well-formed, the encryption key is a KEM key of the
    /// right length, the signing public key encodes or hashes to <paramref name="walletAddress"/>, and
    /// the signature verifies with that key. Never throws for a bad statement; returns why.
    /// </summary>
    public static async Task<EncryptionKeyBindingResult> VerifyAsync(
        ICryptoModule cryptoModule,
        string? walletAddress,
        string? signingAlgorithm,
        byte[]? signingPublicKey,
        string? encryptionAlgorithm,
        int keyVersion,
        byte[]? kemPublicKey,
        byte[]? signature,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(cryptoModule);

        if (string.IsNullOrWhiteSpace(walletAddress)
            || walletAddress.Contains((char)FieldSeparator, StringComparison.Ordinal)
            || signingPublicKey is not { Length: > 0 }
            || kemPublicKey is not { Length: > 0 }
            || signature is not { Length: > 0 }
            || keyVersion < 1)
        {
            return EncryptionKeyBindingResult.Malformed;
        }

        if (!AlgorithmRegistry.TryResolveForSignature(signingAlgorithm, out var signer))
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
        var derivedAddress = new WalletUtilities().PublicKeyToWallet(signingPublicKey, (byte)signer.Network);
        if (!string.Equals(derivedAddress, walletAddress, StringComparison.Ordinal))
            return EncryptionKeyBindingResult.SigningKeyDoesNotMatchAddress;

        var digest = ComputeDigest(walletAddress, kem.CanonicalName, keyVersion, kemPublicKey);
        var status = await cryptoModule.VerifyAsync(
            signature, digest, (byte)signer.Network, signingPublicKey, cancellationToken);

        return status == CryptoStatus.Success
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
