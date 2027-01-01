// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using Microsoft.AspNetCore.Authorization;
using Sorcha.Register.Core.Services;
using Sorcha.Register.Service.Services;
using Sorcha.ServiceClients.OrgInfo;
using Microsoft.Extensions.Hosting;

namespace Sorcha.Register.Service.Authorization;

/// <summary>
/// SEC-016 PR 9 review, blocking finding 1 (confused deputy). Several routes make the Register
/// Service SIGN a control transaction as the register's governance signer — the roster Owner (or,
/// failing one, an Admin), at slot 100 (<see cref="GovernanceSigningService.SelectSigner"/>). The HTTP
/// policy on those routes used to be "any authenticated user", so any caller, even a consumer-tier
/// citizen of another organisation, could have the Register sign as the Owner: rewrite the crypto
/// policy, opt the register in to classical key wrapping, promote DevMode, or raise a proposal.
/// </summary>
/// <remarks>
/// <para>A validator rule cannot fix this: the signature IS the Owner's, so the validator sees a
/// correctly authorised transaction. Only the endpoint knows who asked.</para>
/// <para><b>The rule.</b> The caller's organisation (the JWT <c>org_id</c>, resolved to its canonical
/// wallet by the Tenant Service, never a request field) must be the organisation whose key would
/// sign: the wallet in the selected roster attestation's <c>did:sorcha:w:{address}</c> subject, read
/// from the register's control record. The system register's ceremony-minted Owner carries no wallet;
/// only a platform SystemAdmin may act for it. The routes also require a platform-tier administrator
/// token (endpoint policies); this gate adds the "which organisation" half.</para>
/// </remarks>
public static class GovernanceSignerGate
{
    /// <summary>
    /// Returns <c>null</c> when the caller may make the Register sign as the register's governance
    /// signer, otherwise the response to return (403 / 422).
    /// </summary>
    public static async Task<IResult?> RefuseUnlessSignerOrganisationAsync(
        HttpContext http,
        string registerId,
        IGovernanceRosterService rosterService,
        IOrgInfoClient orgInfo,
        IAuthorizationService authorization,
        CancellationToken cancellationToken)
    {
        var roster = await rosterService.GetCurrentRosterAsync(registerId, cancellationToken);
        if (roster is null)
        {
            return Results.Problem(
                title: "No governance roster",
                detail: $"Register '{registerId}' has no governance roster, so there is no authority to act for.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        var signer = GovernanceSigningService.SelectSigner(roster, preferredSubject: null);
        if (signer is null)
        {
            return Results.Problem(
                title: "No governance signer",
                detail: $"Register '{registerId}' has no Owner or Admin on its roster.",
                statusCode: StatusCodes.Status422UnprocessableEntity);
        }

        if (GovernanceSigningService.IsGenesisSubject(signer.Subject))
        {
            var systemAdmin = await authorization.AuthorizeAsync(http.User, AuthorizationPolicies.RequireSystemAdmin);
            return systemAdmin.Succeeded
                ? null
                : Refuse("not-system-admin",
                    "This register is governed by the system ceremony key; only a platform SystemAdmin may act for it.");
        }

        var signerWallet = GovernanceSigningService.ExtractWalletAddress(signer.Subject);
        var orgClaim = http.User.FindFirst("org_id")?.Value;
        if (signerWallet is null || !Guid.TryParse(orgClaim, out var orgId))
            return Refuse("no-organisation", "The caller's organisation could not be established.");

        var callerWallet = await orgInfo.ResolveCanonicalWalletAddressAsync(orgId, cancellationToken);
        if (callerWallet is null || !string.Equals(callerWallet, signerWallet, StringComparison.Ordinal))
        {
            return Refuse("not-the-signing-organisation",
                "Only the organisation whose key signs for this register (its roster Owner) may do this.");
        }

        return null;
    }

    /// <summary>
    /// Returns <c>null</c> when the caller is a platform SystemAdmin; used where the Register signs as
    /// the system register's ceremony Owner (server-signed approvals, #1465).
    /// </summary>
    public static async Task<IResult?> RefuseUnlessSystemAdminAsync(HttpContext http, IAuthorizationService authorization)
    {
        var systemAdmin = await authorization.AuthorizeAsync(http.User, AuthorizationPolicies.RequireSystemAdmin);
        var platform = await authorization.AuthorizeAsync(http.User, AuthorizationPolicies.RequirePlatformAudience);
        return systemAdmin.Succeeded && platform.Succeeded
            ? null
            : Refuse("not-system-admin",
                "The server signs an approval only for the system register's ceremony Owner, and only for a platform SystemAdmin.");
    }

    private static IResult Refuse(string reason, string detail) =>
        Results.Json(new { error = "Not entitled to act for this register", reason, detail },
            statusCode: StatusCodes.Status403Forbidden);
}
