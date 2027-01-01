// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System;
using System.Security.Cryptography;
using Org.BouncyCastle.Crypto;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Models;

namespace Sorcha.Cryptography.Core;

/// <summary>
/// Domain-separated signatures: the standards' own context mechanism, through BouncyCastle (no new
/// primitives). Ed25519 signs as <b>Ed25519ctx</b> (RFC 8032 §5.1); ML-DSA-65 and SLH-DSA-128s / -192s
/// sign with a non-empty FIPS 204 / FIPS 205 context string.
/// </summary>
/// <remarks>
/// <para>
/// <b>Why.</b> A signature made here can never be produced by the platform's generic signing path,
/// whatever bytes that path is asked to sign, prehashed or not: that path signs pure Ed25519 (no dom2
/// prefix) and ML-DSA / SLH-DSA with an EMPTY context, so the signed message representatives differ
/// in a byte an ordinary signer cannot choose (FIPS 204: M' = 0 ‖ |ctx| ‖ ctx ‖ M). A statement signed
/// here is therefore not forgeable through any sign endpoint (SEC-016 PR 8 review, finding A).
/// </para>
/// <para>
/// <b>NIST P-256 is deliberately unsupported.</b> ECDSA has no context input and signs a digest, and
/// the wallet exposes prehashed primary-key signing to trusted services, so no construction over
/// P-256 is unreachable from that oracle. Callers must treat P-256 as "cannot make this statement".
/// </para>
/// </remarks>
public static class ContextSignatures
{
    /// <summary>True when <paramref name="network"/> has a standard context-signature mode supported here.</summary>
    public static bool Supports(WalletNetworks network) => network is
        WalletNetworks.ED25519 or WalletNetworks.ML_DSA_65 or WalletNetworks.SLH_DSA_128s or WalletNetworks.SLH_DSA_192s;

    /// <summary>
    /// Signs <paramref name="message"/> under <paramref name="context"/> (1–255 bytes).
    /// <paramref name="privateKey"/> is in the format <c>CryptoModule.GenerateKeySetAsync</c> returns
    /// (Ed25519: the 64-byte libsodium secret key, seed first).
    /// </summary>
    public static CryptoResult<byte[]> Sign(WalletNetworks network, byte[] message, byte[] privateKey, byte[] context)
    {
        ArgumentNullException.ThrowIfNull(message);
        ArgumentNullException.ThrowIfNull(privateKey);
        if (context is not { Length: > 0 and <= 255 })
            return CryptoResult<byte[]>.Failure(CryptoStatus.InvalidParameter, "A signing context of 1-255 bytes is required");

        try
        {
            var signer = CreateSigner(network, forSigning: true, privateKey, context, out var seed);
            try
            {
                signer.BlockUpdate(message, 0, message.Length);
                return CryptoResult<byte[]>.Success(signer.GenerateSignature());
            }
            finally
            {
                if (seed is not null)
                    CryptographicOperations.ZeroMemory(seed);
            }
        }
        catch (NotSupportedException ex)
        {
            return CryptoResult<byte[]>.Failure(CryptoStatus.InvalidParameter, ex.Message);
        }
        catch (Exception ex)
        {
            return CryptoResult<byte[]>.Failure(CryptoStatus.SigningFailed, $"Context signing failed: {ex.Message}");
        }
    }

    /// <summary>Verifies a signature made by <see cref="Sign"/> under the same <paramref name="context"/>.</summary>
    public static bool Verify(WalletNetworks network, byte[] message, byte[] signature, byte[] publicKey, byte[] context)
    {
        if (message is null || signature is not { Length: > 0 } || publicKey is not { Length: > 0 }
            || context is not { Length: > 0 and <= 255 } || !Supports(network))
        {
            return false;
        }

        try
        {
            var verifier = CreateSigner(network, forSigning: false, publicKey, context, out _);
            verifier.BlockUpdate(message, 0, message.Length);
            return verifier.VerifySignature(signature);
        }
        catch
        {
            return false;
        }
    }

    private static ISigner CreateSigner(WalletNetworks network, bool forSigning, byte[] key, byte[] context, out byte[]? seed)
    {
        seed = null;
        switch (network)
        {
            case WalletNetworks.ED25519:
            {
                var signer = new Ed25519ctxSigner(context);
                if (forSigning)
                {
                    // libsodium's 64-byte secret key is seed ‖ public key; RFC 8032 keys are the seed.
                    if (key.Length != 64 && key.Length != 32)
                        throw new ArgumentException("Ed25519 private key must be 32 or 64 bytes");
                    seed = key[..32];
                    signer.Init(true, new Ed25519PrivateKeyParameters(seed, 0));
                }
                else
                {
                    signer.Init(false, new Ed25519PublicKeyParameters(key, 0));
                }
                return signer;
            }
            case WalletNetworks.ML_DSA_65:
            {
                var signer = new MLDsaSigner(MLDsaParameters.ml_dsa_65, deterministic: true);
                ICipherParameters k = forSigning
                    ? MLDsaPrivateKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, key)
                    : MLDsaPublicKeyParameters.FromEncoding(MLDsaParameters.ml_dsa_65, key);
                signer.Init(forSigning, new ParametersWithContext(k, context));
                return signer;
            }
            case WalletNetworks.SLH_DSA_128s:
            case WalletNetworks.SLH_DSA_192s:
            {
                var parameters = network == WalletNetworks.SLH_DSA_128s
                    ? SlhDsaParameters.slh_dsa_sha2_128s
                    : SlhDsaParameters.slh_dsa_sha2_192s;
                var signer = new SlhDsaSigner(parameters, deterministic: true);
                ICipherParameters k = forSigning
                    ? SlhDsaPrivateKeyParameters.FromEncoding(parameters, key)
                    : SlhDsaPublicKeyParameters.FromEncoding(parameters, key);
                signer.Init(forSigning, new ParametersWithContext(k, context));
                return signer;
            }
            default:
                throw new NotSupportedException(
                    $"{network} has no standard context-signature mode; it cannot make a domain-separated statement.");
        }
    }
}
