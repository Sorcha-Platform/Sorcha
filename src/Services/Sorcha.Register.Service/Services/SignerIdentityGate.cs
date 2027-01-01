// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Diagnostics.Metrics;
using Sorcha.Register.Models;
using Sorcha.Validator.Core.Validators;

namespace Sorcha.Register.Service.Services;

/// <summary>
/// SEC-016 PR 10d: the docket-write check over signer identity.
/// </summary>
/// <remarks>
/// <para>
/// <b>Local validator write</b> (the node's own validator sealing): a transaction that carries
/// <see cref="TransactionModel.Signatures"/> is refused unless it agrees with its legacy
/// <see cref="TransactionModel.Signature"/> and verifies under TODAY's policy with its sender anchored —
/// exactly the rules the Validator applied to it on submission (signature verification, the
/// <c>VAL_SIG_004</c> address anchor), so a docket the Validator could legitimately have sealed is never
/// refused. A 422 here comes after the Validator has confirmed its lease, so it would lose every
/// transaction in the batch: the gate must never apply a rule the Validator did not. The proposer
/// signature is therefore recorded, not enforced (the Validator does not verify its own).
/// </para>
/// <para>
/// <b>Replicated write</b> (the Peer Service finalising a docket from another node): nothing is refused.
/// Refusing a historical docket would stall replication at that height forever. Every document is
/// verified as HISTORY (<c>historical: true</c>: an algorithm disabled since is still verifiable),
/// including legacy-shaped ones, and the verdict is logged and counted
/// (<c>sorcha_signer_identity_verdict_total</c>).
/// </para>
/// <para>
/// <b>What "Verified" means.</b> Signer identity is outside every hash, so a relay can rewrite or strip
/// <c>Signatures[]</c> / <c>ProposerSignature</c> undetected: stripped, a document simply reads as legacy;
/// rewritten with the relay's own valid signature over the same digest, it still verifies. Verified
/// means signature-valid, not provenance-proven, until signer identity is committed (candidate: PR 11,
/// roster-checked proposer).
/// </para>
/// </remarks>
internal static class SignerIdentityGate
{
    /// <summary>Meter for signer-identity verdicts.</summary>
    internal const string MeterName = "Sorcha.Register.SignerIdentity";

    private static readonly Meter Meter = new(MeterName);

    private static readonly Counter<long> Verdicts = Meter.CreateCounter<long>(
        "sorcha_signer_identity_verdict_total",
        description: "Signer-identity re-verification verdicts at the docket write, by origin, subject and verdict.");

    /// <summary>What was refused, and why.</summary>
    internal sealed record Refusal(string Subject, StoredSignatureResult Result);

    /// <summary>
    /// The first refusal on a local write, or null when the write may proceed. A replicated write is
    /// never refused.
    /// </summary>
    internal static async Task<Refusal?> CheckDocketWriteAsync(
        StoredSignatureVerifier verifier,
        string registerId,
        string docketHash,
        LedgerSignature? proposerSignature,
        IReadOnlyList<TransactionModel>? transactions,
        bool replicated,
        ILogger logger,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifier);
        ArgumentNullException.ThrowIfNull(logger);
        var origin = replicated ? "replicated" : "local";

        if (proposerSignature is not null)
        {
            var proposer = await verifier.VerifyProposerAsync(new DocketHeader
            {
                RegisterId = registerId,
                Hash = docketHash,
                ProposerSignature = proposerSignature,
            }, historical: replicated, cancellationToken);
            Record(origin, "proposer", proposer);
            if (proposer.IsRefusal)
            {
                logger.LogWarning(
                    "[register] {Origin} docket {DocketHash} for register {RegisterId}: proposer signature does not verify ({Code}: {Reason}); recorded, not refused",
                    origin, docketHash, registerId, proposer.Code, proposer.Reason);
            }
        }

        foreach (var transaction in transactions ?? [])
        {
            if (transaction.Signatures is null && !replicated)
                continue; // the Validator's projection always writes Signatures[]; nothing to check

            var verdict = await verifier.VerifyTransactionAsync(transaction, historical: replicated, cancellationToken);
            Record(origin, "transaction", verdict);

            if (!verdict.IsRefusal)
                continue;

            if (!replicated)
                return new Refusal($"transaction {transaction.TxId}", verdict);

            logger.LogWarning(
                "[register] replicated transaction {TxId} for register {RegisterId} does not re-verify ({Code}: {Reason}); accepted, verdict recorded",
                transaction.TxId, registerId, verdict.Code, verdict.Reason);
        }

        return null;
    }

    private static void Record(string origin, string subject, StoredSignatureResult result) =>
        Verdicts.Add(1,
            new KeyValuePair<string, object?>("origin", origin),
            new KeyValuePair<string, object?>("subject", subject),
            new KeyValuePair<string, object?>("verdict", result.Verdict.ToString()));
}
