// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;

namespace Sorcha.Register.Models;

/// <summary>
/// The rules for reading a register's roster out of its transactions — ONE home, used by the Validator
/// (<c>GovernanceRosterService</c>, <c>DocketSigningRoster</c>) and by the Peer's replication gate, so a replica
/// and a validator cannot resolve different rosters from the same ledger (SEC-016 PR 11d, review F1/F7).
/// </summary>
/// <remarks>
/// <para>
/// <b>Two rules, because the Validator has two.</b> The genesis docket's roster is the first transaction in it
/// whose payload carries a validator roster, in either control-payload shape (<see cref="GenesisValidators"/> —
/// the system-register ceremony writes a bare <see cref="RegisterControlRecord"/>, register creation writes the
/// <see cref="ControlTransactionPayload"/> wrapper). From docket 1 the roster is the LAST transaction, in ledger
/// order, whose payload is a wrapper carrying a populated roster — attestations or validators
/// (<see cref="LatestRoster"/>).
/// </para>
/// <para>
/// <b>Only <c>Payloads[0]</c> is read.</b> A Merkle leaf commits to <c>Payloads[0].Hash</c> alone, so any other
/// payload is unbound; reading "every payload, last wins" let a relay append a second payload carrying a roster
/// of its choosing (review F1).
/// </para>
/// </remarks>
public static class ValidatorRosterResolution
{
    private static readonly JsonSerializerOptions CaseInsensitive = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Decodes a stored payload: base64url, or legacy base64 (<c>+</c>, <c>/</c>, <c>=</c>). Null when neither.</summary>
    public static byte[]? DecodePayloadData(string? payloadData)
    {
        if (string.IsNullOrWhiteSpace(payloadData))
            return null;

        try
        {
            return payloadData.Contains('+') || payloadData.Contains('/') || payloadData.Contains('=')
                ? Convert.FromBase64String(payloadData)
                : System.Buffers.Text.Base64Url.DecodeFromChars(payloadData);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    /// <summary>The wrapper-shaped control payload in <paramref name="payloadJson"/>, or null.</summary>
    public static ControlTransactionPayload? TryReadControlPayload(ReadOnlySpan<byte> payloadJson)
    {
        if (payloadJson.IsEmpty)
            return null;

        try
        {
            return JsonSerializer.Deserialize<ControlTransactionPayload>(payloadJson, CaseInsensitive);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// A populated roster: at least one attestation or one validator. A wrapper deserialised from non-governance
    /// bytes has a default roster with neither, and is not one.
    /// </summary>
    public static bool IsPopulatedRoster(ControlTransactionPayload? payload) =>
        payload?.Roster is { } roster
        && (roster.Attestations is { Count: > 0 } || roster.Validators?.Validators is { Count: > 0 });

    /// <summary>The populated roster carried by <paramref name="transaction"/>'s <c>Payloads[0]</c>, or null.</summary>
    public static RegisterControlRecord? TryReadRoster(TransactionModel transaction)
    {
        ArgumentNullException.ThrowIfNull(transaction);
        if (transaction.Payloads is not { Length: > 0 })
            return null;

        var payload = TryReadControlPayload(DecodePayloadData(transaction.Payloads[0].Data));
        return IsPopulatedRoster(payload) ? payload!.Roster : null;
    }

    /// <summary>
    /// The latest populated roster among <paramref name="ledgerOrder"/> (the last one wins), with its transaction.
    /// </summary>
    public static (TransactionModel Transaction, RegisterControlRecord Roster)? LatestRoster(
        IReadOnlyList<TransactionModel> ledgerOrder)
    {
        ArgumentNullException.ThrowIfNull(ledgerOrder);
        for (var i = ledgerOrder.Count - 1; i >= 0; i--)
        {
            if (TryReadRoster(ledgerOrder[i]) is { } roster)
                return (ledgerOrder[i], roster);
        }

        return null;
    }

    /// <summary>
    /// The genesis docket's validator roster: the first of <paramref name="payloadsJson"/> (each transaction's
    /// payload JSON, in docket order) that carries validators, in either control-payload shape. Null when none.
    /// </summary>
    public static IReadOnlyList<ValidatorRosterEntry>? GenesisValidators(IEnumerable<string> payloadsJson)
    {
        ArgumentNullException.ThrowIfNull(payloadsJson);
        foreach (var json in payloadsJson)
        {
            if (RegisterControlPayloadReader.TryRead(json)?.Validators?.Validators is { Count: > 0 } validators)
                return validators;
        }

        return null;
    }
}
