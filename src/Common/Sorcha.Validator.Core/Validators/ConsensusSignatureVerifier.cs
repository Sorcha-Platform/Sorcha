// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Cryptography.Enums;
using Sorcha.Cryptography.Interfaces;
using Sorcha.Cryptography.Utilities;
using Sorcha.Register.Models;
using Sorcha.Wallet.Contracts.Constants;

namespace Sorcha.Validator.Core.Validators;

/// <summary>Why a consensus signature was accepted or refused.</summary>
public enum ConsensusSignatureVerdict
{
    /// <summary>The key is an active docket-signing key on the roster, the claimed algorithm is the
    /// roster entry's, and the signature verifies under it.</summary>
    Verified,

    /// <summary>No roster was available to judge the signer against. Never a pass.</summary>
    NoRoster,

    /// <summary>The claimed algorithm is not an enabled signing algorithm in the registry.</summary>
    UnsupportedAlgorithm,

    /// <summary>The key, signature or signed digest is missing or has the wrong shape.</summary>
    Malformed,

    /// <summary>The key is not an active <c>sorcha:docket-signing</c> entry on the roster.</summary>
    NotOnRoster,

    /// <summary>The key is on the roster, but under a different algorithm than the one claimed
    /// (SEC-016 design §4.4).</summary>
    AlgorithmDisagreesWithRoster,

    /// <summary>The signature does not verify.</summary>
    InvalidSignature,
}

/// <summary>The result of <see cref="ConsensusSignatureVerifier.VerifyAsync"/>.</summary>
/// <param name="Verdict">What was established.</param>
/// <param name="Reason">Why, for an operator.</param>
/// <param name="RosterEntry">The roster entry the signer matched, when it matched one.</param>
public sealed record ConsensusSignatureResult(
    ConsensusSignatureVerdict Verdict,
    string Reason,
    ValidatorRosterEntry? RosterEntry = null)
{
    /// <summary>True only for <see cref="ConsensusSignatureVerdict.Verified"/>.</summary>
    public bool IsValid => Verdict == ConsensusSignatureVerdict.Verified;
}

/// <summary>
/// Verifies a consensus signature — a docket proposer's signature or a validator's vote — locally, against
/// the register's on-ledger validator roster (SEC-016 design §4.4–4.6, research F8).
/// </summary>
/// <remarks>
/// <para>
/// <b>Why local.</b> Consensus used to ask the Wallet Service's <c>/verify</c> endpoint. That endpoint
/// SHA-256'd the UTF-8 bytes of the <em>hex</em> docket hash, while every signer signs the raw 32 bytes
/// (<c>Convert.FromHexString</c>, pre-hashed), and it decoded base64 where the caller sent base64url. It also
/// mapped only the classical algorithms. So no proposer or vote signature could ever verify there, for any
/// algorithm. Verification is now one function every validator runs on the same inputs, so every validator
/// reaches the same verdict.
/// </para>
/// <para>
/// <b>Fail closed.</b> The algorithm resolves through <see cref="AlgorithmRegistry.TryResolveForSignature"/>;
/// an unknown, disabled or non-signing label is refused. Signature length is never used to infer one.
/// </para>
/// <para>
/// <b>Authority, not just validity.</b> A signature that verifies proves only that its key made it. The key
/// must also be an <see cref="ValidatorKeyStatus.Active"/> roster entry under
/// <see cref="SorchaDerivationPaths.DocketSigning"/> — the purpose key a node declares for sealing. The
/// roster is purpose-keyed (CLAUDE.md pattern 23): the same node's <c>sorcha:blueprint-publish</c> key is a
/// different key and must not pass as a docket signer. The entry is matched by KEY, never by validator id,
/// because a docket names its proposer by the configured validator id while the roster names it by wallet
/// address.
/// </para>
/// <para>
/// <b>Algorithm agreement (design §4.4).</b> The algorithm the signature claims must be the algorithm the
/// roster entry records. A roster entry is a statement "this key signs under this algorithm"; a signature
/// that claims otherwise is refused even if it would verify.
/// </para>
/// </remarks>
public sealed class ConsensusSignatureVerifier
{
    private readonly ICryptoModule _crypto;

    /// <summary>Creates the verifier.</summary>
    public ConsensusSignatureVerifier(ICryptoModule crypto)
    {
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
    }

    /// <summary>
    /// The bytes a docket's proposer signs: the raw 32 bytes of its hex docket hash. Null when the hash is not
    /// 64 hex characters.
    /// </summary>
    public static byte[]? DocketDigest(string? docketHashHex)
    {
        if (string.IsNullOrWhiteSpace(docketHashHex) || docketHashHex.Length != 64)
            return null;

        try
        {
            return Convert.FromHexString(docketHashHex);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The docket-signing entries of a roster that may sign a live docket or vote: active, under
    /// <see cref="SorchaDerivationPaths.DocketSigning"/>.
    /// </summary>
    public static IReadOnlyList<ValidatorRosterEntry> DocketSigners(IEnumerable<ValidatorRosterEntry>? roster) =>
        roster?
            .Where(v => v.Status == ValidatorKeyStatus.Active)
            .Where(v => string.Equals(v.DerivationContext, SorchaDerivationPaths.DocketSigning, StringComparison.Ordinal))
            .ToList()
        ?? [];

    /// <summary>
    /// Verifies one consensus signature over a 32-byte digest, against a roster.
    /// </summary>
    /// <param name="algorithm">The algorithm the signature claims.</param>
    /// <param name="publicKey">The key the signature claims.</param>
    /// <param name="signature">The signature bytes.</param>
    /// <param name="digest">The signed 32 bytes (for a proposer, <see cref="DocketDigest"/>).</param>
    /// <param name="roster">The register's validator roster entries (all purposes; filtered here).</param>
    /// <param name="cancellationToken">Cancellation.</param>
    public async Task<ConsensusSignatureResult> VerifyAsync(
        string? algorithm,
        byte[]? publicKey,
        byte[]? signature,
        byte[]? digest,
        IEnumerable<ValidatorRosterEntry>? roster,
        CancellationToken cancellationToken = default)
    {
        var signers = DocketSigners(roster);
        if (signers.Count == 0)
        {
            return new(ConsensusSignatureVerdict.NoRoster,
                $"the register's roster has no active '{SorchaDerivationPaths.DocketSigning}' entry to judge the signer against");
        }

        if (!AlgorithmRegistry.TryResolveForSignature(algorithm, out var claimed))
        {
            return new(ConsensusSignatureVerdict.UnsupportedAlgorithm,
                $"'{algorithm}' is not an enabled signing algorithm");
        }

        if (publicKey is not { Length: > 0 } || signature is not { Length: > 0 })
            return new(ConsensusSignatureVerdict.Malformed, "the signature carries no key or no signature bytes");

        if (digest is not { Length: 32 })
            return new(ConsensusSignatureVerdict.Malformed, "the signed digest is not 32 bytes");

        var entry = signers.FirstOrDefault(v => GovernanceKeyMatcher.Matches(v.PublicKey, publicKey));
        if (entry is null)
        {
            return new(ConsensusSignatureVerdict.NotOnRoster,
                $"the signing key is not an active '{SorchaDerivationPaths.DocketSigning}' key on the register's roster");
        }

        if (!AlgorithmRegistry.TryResolve(entry.Algorithm.ToString(), out var recorded)
            || recorded.Network != claimed.Network)
        {
            return new(ConsensusSignatureVerdict.AlgorithmDisagreesWithRoster,
                $"the signature claims {claimed.CanonicalName} but the roster records this key as {entry.Algorithm}",
                entry);
        }

        var status = await _crypto.VerifyAsync(signature, digest, (byte)claimed.Network, publicKey, cancellationToken);
        return status == CryptoStatus.Success
            ? new(ConsensusSignatureVerdict.Verified,
                $"verifies under {claimed.CanonicalName} with an active docket-signing key on the roster", entry)
            : new(ConsensusSignatureVerdict.InvalidSignature,
                $"the signature does not verify under {claimed.CanonicalName}", entry);
    }
}
