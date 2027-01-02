// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Text.Json;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Models;
using Sorcha.Validator.Service.Models;

namespace Sorcha.Validator.Service.Services;

/// <summary>
/// The roster a docket's proposer and its voters are judged against (SEC-016 PR 11a). One resolver for
/// every consensus path — <see cref="ConsensusEngine"/> (proposer and votes) and <see cref="DocketConfirmer"/>
/// — so they cannot disagree about whose signature counts.
/// </summary>
/// <remarks>
/// <para>
/// <b>Docket 1 onwards:</b> the register's current SEALED roster, read from this node's own copy of the
/// ledger (<see cref="IGovernanceRosterService"/>), so every validator judges against chain state rather
/// than against a peer's claim.
/// </para>
/// <para>
/// <b>The genesis docket (0):</b> no roster is sealed yet, so it is the roster carried by the docket's own
/// control transaction — trust on first use, as the Peer's replica treats docket 0. That transaction is
/// itself validated with the rest of the docket. A docket 0 on a register that ALREADY has a sealed roster
/// is a second genesis and is refused. No roster ⇒ null, and <c>ConsensusSignatureVerifier</c> refuses
/// (fail closed).
/// </para>
/// </remarks>
public sealed class DocketSigningRoster
{
    private readonly IGovernanceRosterService _rosterService;

    /// <summary>Creates the resolver.</summary>
    public DocketSigningRoster(IGovernanceRosterService rosterService)
    {
        _rosterService = rosterService ?? throw new ArgumentNullException(nameof(rosterService));
    }

    /// <summary>Resolves the roster entries (all purposes) that apply to <paramref name="docket"/>.</summary>
    public async Task<IReadOnlyList<ValidatorRosterEntry>?> ResolveAsync(
        Docket docket, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(docket);

        var sealedRoster = await _rosterService.GetCurrentRosterAsync(docket.RegisterId, cancellationToken);

        if (docket.DocketNumber == 0)
        {
            // A second genesis: this register already has a sealed roster, so a docket 0 bringing its own
            // roster would let its proposer choose who judges it. Refuse (no roster ⇒ the verifier refuses).
            if (sealedRoster is not null)
                return null;

            return FromGenesisDocket(docket);
        }

        return sealedRoster?.ControlRecord?.Validators?.Validators;
    }

    /// <summary>The roster carried by a genesis docket's own control transaction, or null.</summary>
    public static IReadOnlyList<ValidatorRosterEntry>? FromGenesisDocket(Docket docket)
    {
        foreach (var transaction in docket.Transactions)
        {
            if (transaction.Payload.ValueKind != JsonValueKind.Object)
                continue;

            var record = RegisterControlPayloadReader.TryRead(transaction.Payload.GetRawText());
            if (record?.Validators?.Validators is { Count: > 0 } genesisRoster)
                return genesisRoster;
        }

        return null;
    }
}
