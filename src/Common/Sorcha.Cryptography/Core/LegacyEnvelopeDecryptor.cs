// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Sodium;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;

namespace Sorcha.Cryptography.Core;

/// <summary>
/// The ONLY classical (pre-quantum) unwrap path in Sorcha (SEC-016 design §3.3, boundary B11):
/// opens keys and payloads that were wrapped to a wallet's signing key before the post-quantum
/// cut-over. <b>Decrypt only.</b> There is deliberately no encrypt member here; a reflection test pins
/// that, and <c>scripts/check-classical-defaults.ps1</c> forbids the classical encrypt calls outside
/// the places its ratchet lists.
/// </summary>
/// <remarks>
/// <list type="bullet">
///   <item><b>Ed25519:</b> an X25519 sealed box (libsodium <c>crypto_box_seal</c>) made to the
///   Ed25519 key converted to Curve25519.</item>
///   <item><b>NIST P-256:</b> Sorcha's ECIES: ephemeral P-256 ECDH, SHA-256 KDF with the
///   <c>"SorchaECIES"</c> suffix, AES-256-GCM. Layout
///   <c>[ephemeral X 32][ephemeral Y 32][nonce 12][ciphertext][tag 16]</c>.</item>
/// </list>
/// The constructions are unchanged from the code they were moved out of (<c>CryptoModule</c>), so every
/// wrap already on a ledger still opens. The converted Curve25519 secret and the ECDH secret are zeroed.
/// </remarks>
public static class LegacyEnvelopeDecryptor
{
    /// <summary>"SorchaECIES", the KDF suffix of the legacy P-256 ECIES.</summary>
    private static readonly byte[] EciesKdfSuffix = [0x53, 0x6F, 0x72, 0x63, 0x68, 0x61, 0x45, 0x43, 0x49, 0x45, 0x53];

    /// <summary>
    /// Opens a legacy X25519 sealed box made to an Ed25519 signing key.
    /// </summary>
    /// <param name="ciphertext">The sealed box.</param>
    /// <param name="ed25519PrivateKey">The wallet's 64-byte Ed25519 secret key.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task<CryptoResult<byte[]>> DecryptEd25519SealedBoxAsync(
        byte[] ciphertext, byte[] ed25519PrivateKey, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (ed25519PrivateKey.Length != 64)
                return CryptoResult<byte[]>.Failure(CryptoStatus.InvalidKey, "ED25519 private key must be 64 bytes");

            // Convert Ed25519 private key to Curve25519 for decryption
            var curve25519PrivateKey = PublicKeyAuth.ConvertEd25519SecretKeyToCurve25519SecretKey(ed25519PrivateKey);
            try
            {
                // Extract public key from private key and convert to Curve25519
                var ed25519PublicKey = PublicKeyAuth.ExtractEd25519PublicKeyFromEd25519SecretKey(ed25519PrivateKey);
                var curve25519PublicKey = PublicKeyAuth.ConvertEd25519PublicKeyToCurve25519PublicKey(ed25519PublicKey);

                var plaintext = SealedPublicKeyBox.Open(ciphertext, curve25519PrivateKey, curve25519PublicKey);

                return CryptoResult<byte[]>.Success(plaintext);
            }
            finally
            {
                CryptographicOperations.ZeroMemory(curve25519PrivateKey);
            }
        }, cancellationToken);
    }

    /// <summary>
    /// Opens a legacy Sorcha ECIES ciphertext made to a NIST P-256 signing key.
    /// </summary>
    /// <param name="ciphertext">The ECIES ciphertext.</param>
    /// <param name="p256PrivateKey">The wallet's 32-byte P-256 private scalar.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    public static Task<CryptoResult<byte[]>> DecryptNistP256EciesAsync(
        byte[] ciphertext, byte[] p256PrivateKey, CancellationToken cancellationToken = default)
    {
        return Task.Run(() =>
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (p256PrivateKey.Length != 32)
                return CryptoResult<byte[]>.Failure(CryptoStatus.InvalidKey, "NIST P-256 private key must be 32 bytes");

            // Minimum: 64 (ephemeral pub) + 12 (nonce) + 1 (min cipher) + 16 (tag) = 93
            if (ciphertext.Length < 93)
                return CryptoResult<byte[]>.Failure(CryptoStatus.InvalidParameter, "Ciphertext too short for ECIES");

            // 1. Unpack: [ephemeral X (32)] [ephemeral Y (32)] [nonce (12)] [ciphertext (var)] [tag (16)]
            var ephemeralX = ciphertext[..32];
            var ephemeralY = ciphertext[32..64];
            var nonce = ciphertext[64..76];
            var encryptedData = ciphertext[76..^16];
            var tag = ciphertext[^16..];

            // 2. Import ephemeral public key
            var ephemeralParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                Q = new ECPoint { X = ephemeralX, Y = ephemeralY }
            };
            using var ephemeralKey = ECDiffieHellman.Create(ephemeralParams);

            // 3. Import our private key for ECDH
            var recipientParams = new ECParameters
            {
                Curve = ECCurve.NamedCurves.nistP256,
                D = p256PrivateKey
            };
            using var recipientKey = ECDiffieHellman.Create(recipientParams);

            // 4. ECDH + SHA-256 KDF to derive the AES key (as the legacy encrypt did)
            var sharedSecret = recipientKey.DeriveKeyFromHash(
                ephemeralKey.PublicKey,
                HashAlgorithmName.SHA256,
                null,
                EciesKdfSuffix);
            var aesKey = sharedSecret[..32];
            try
            {
                // 5. AES-256-GCM decrypt
                var plaintext = new byte[encryptedData.Length];
                using var aes = new AesGcm(aesKey, 16);
                aes.Decrypt(nonce, encryptedData, tag, plaintext);

                return CryptoResult<byte[]>.Success(plaintext);
            }
            finally
            {
                // 6. Zeroize
                CryptographicOperations.ZeroMemory(sharedSecret);
                CryptographicOperations.ZeroMemory(aesKey);
            }
        }, cancellationToken);
    }
}
