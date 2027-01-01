// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Sorcha.Register.Models;
using Sorcha.Validator.Core.Validators;

namespace Sorcha.Register.Service.Services;

/// <summary>
/// SEC-016 PR 10d: the docket-write check over signer identity. A docket whose
/// <see cref="DocketHeader.ProposerSignature"/> is present must verify over its hash, and every
/// transaction that carries <see cref="TransactionModel.Signatures"/> must agree with its legacy
/// <see cref="TransactionModel.Signature"/> and verify from its own data. Legacy-shaped input is
/// accepted as before.
/// </summary>
/// <remarks>
/// Only <see cref="StoredSignatureVerdict.Invalid"/> refuses. <see cref="StoredSignatureVerdict.Unverifiable"/>
/// cannot arise for a document that carries signer identity except as "no proposer signature", which
/// is the legacy shape.
/// </remarks>
internal static class SignerIdentityGate
{
    /// <summary>What was refused, and why.</summary>
    internal sealed record Refusal(string Subject, StoredSignatureResult Result);

    /// <summary>The first refusal, or null when the docket write may proceed.</summary>
    internal static async Task<Refusal?> CheckDocketWriteAsync(
        StoredSignatureVerifier verifier,
        string registerId,
        string docketHash,
        LedgerSignature? proposerSignature,
        IReadOnlyList<TransactionModel>? transactions,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(verifier);

        if (proposerSignature is not null)
        {
            var proposer = await verifier.VerifyProposerAsync(new DocketHeader
            {
                RegisterId = registerId,
                Hash = docketHash,
                ProposerSignature = proposerSignature,
            }, cancellationToken);
            if (proposer.IsRefusal)
                return new Refusal("proposerSignature", proposer);
        }

        foreach (var transaction in transactions ?? [])
        {
            if (transaction.Signatures is null)
                continue;

            var verdict = await verifier.VerifyTransactionAsync(transaction, cancellationToken);
            if (verdict.IsRefusal)
                return new Refusal($"transaction {transaction.TxId}", verdict);
        }

        return null;
    }
}
