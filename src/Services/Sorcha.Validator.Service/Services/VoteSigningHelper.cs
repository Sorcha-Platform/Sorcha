// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Security.Cryptography;
using System.Text;

namespace Sorcha.Validator.Service.Services;

/// <summary>
/// The bytes a consensus vote signs (SEC-016 PR 11b, design D4).
/// </summary>
/// <remarks>
/// <para>
/// <c>SHA-256(UTF-8("sorcha:consensus-vote:v1" ␟ registerId ␟ docketHash ␟ decision ␟ validatorId))</c>, where
/// <c>␟</c> is U+001F and <c>decision</c> is <c>approve</c> or <c>reject</c>. Signed pre-hashed with the voter's
/// <c>sorcha:docket-signing</c> key — the key the roster holds — so a vote is verifiable against the roster.
/// </para>
/// <para>
/// <b>Why not the docket hash, as before.</b> Votes used to sign the raw docket hash. With votes moving onto the
/// same key a proposer signs with, that would make a vote and a proposer signature the same bytes under the same
/// key — a relay could present any confirmer's vote as the docket's <c>ProposerSignature</c> and it would pass the
/// roster check. Approve and reject also signed identical bytes, so the decision was unsigned. The domain tag
/// separates a vote from a proposer signature (which signs the docket hash itself, never a tagged digest), and
/// the decision and the voter's claimed id are bound into what is signed.
/// </para>
/// <para>
/// Changing these bytes is a wire change between validators. It is safe now only because no vote could verify
/// before SEC-016 PR 11a (research F8), so no deployed validator depends on the old form.
/// </para>
/// </remarks>
public static class VoteSigningHelper
{
    /// <summary>The domain tag. Bump the version to change the format.</summary>
    public const string DomainTag = "sorcha:consensus-vote:v1";

    private const char Separator = '\u001F';

    /// <summary>The 32-byte digest a vote signs.</summary>
    /// <param name="registerId">The register the docket belongs to.</param>
    /// <param name="docketHash">The hex hash of the docket voted on.</param>
    /// <param name="approved">The decision.</param>
    /// <param name="validatorId">The voter's claimed validator id.</param>
    public static byte[] VoteDigest(string registerId, string docketHash, bool approved, string validatorId)
    {
        ArgumentNullException.ThrowIfNull(registerId);
        ArgumentNullException.ThrowIfNull(docketHash);
        ArgumentNullException.ThrowIfNull(validatorId);

        var canonical = string.Join(Separator,
            DomainTag, registerId, docketHash.ToLowerInvariant(), approved ? "approve" : "reject", validatorId);
        return SHA256.HashData(Encoding.UTF8.GetBytes(canonical));
    }
}
