// SPDX-License-Identifier: MIT
// Copyright (c) 2026 Sorcha Contributors

using System.Buffers.Text;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentValidation;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Sorcha.CitizenWallet.Abstractions.Models;
using Sorcha.ServiceClients.Auth;
using Sorcha.ServiceClients.Inbox;
using Sorcha.ServiceClients.PlatformUserDevice;
using Sorcha.ServiceDefaults;
using Sorcha.Tenant.Models.Identity;
using Sorcha.Wallet.Core.Domain;
using Sorcha.Wallet.Core.Repositories.Interfaces;
using Sorcha.Wallet.Service.Services.Interfaces;

namespace Sorcha.Wallet.Service.Endpoints;

/// <summary>
/// Citizen wallet PWA endpoints (Feature 114). Mounted under <c>/api/v1/wallet/*</c>.
/// These are consumer-tier surfaces (spec 136): they require the JWT to carry the installation's
/// consumer audience (<c>{installation}:consumer</c>), enforced by the
/// <see cref="Microsoft.Extensions.Hosting.AuthorizationPolicies.RequireConsumerAudience"/> policy.
/// </summary>
public static class CitizenWalletEndpoints
{
    private const string CitizenWalletPolicyName = "CitizenWalletAudience";

    /// <summary>Maps the citizen wallet endpoints.</summary>
    public static IEndpointRouteBuilder MapCitizenWalletEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/v1/wallet")
            .WithTags("Citizen Wallet")
            // Spec 136: consumer-tier surface — only an installation consumer token ({install}:consumer)
            // is accepted; a platform or service token is refused at the audience layer (SC-002).
            .RequireAuthorization("RequireConsumerAudience")
            .RequireRateLimiting(RateLimitPolicies.Strict);

        group.MapPost("/devices/enrol", EnrolDevice)
            .WithName("EnrolCitizenDevice")
            .WithSummary("Enrol a citizen wallet device (PWA)")
            .WithDescription(
                "Generates (if absent) the citizen's holder key under sorcha:citizen-holder, " +
                "issues a device delegation credential signed by the holder key, allocates a " +
                "status-list slot, persists the device on the Tenant Service, and returns " +
                "everything the wallet needs to operate offline. Rate-limited (Strict).")
            .Produces<DeviceEnrolmentResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status409Conflict);

        group.MapGet("/credentials", ListCredentials)
            .WithName("ListCitizenCredentials")
            .WithSummary("Full credential snapshot for the authenticated citizen")
            .WithDescription(
                "Returns every credential currently issued to the citizen. Used by a " +
                "freshly-enrolled wallet to seed its cache; subsequent updates flow " +
                "through GET /api/v1/wallet/sync.")
            .Produces<CredentialListResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapGet("/holder-keys", GetHolderKeys)
            .WithName("GetCitizenHolderKeys")
            .WithSummary("Get the citizen's holder + encryption public keys")
            .WithDescription(
                "Feature 137 (cross-node submission). Resolves the caller's slot-108 holder public " +
                "JWK (for the SD-JWT cnf binding) and wallet encryption public key (for the on-register " +
                "AEAD envelope) from the citizen JWT. SEC-016: the encryption key is the wallet's ML-KEM-768 " +
                "envelope key with its key-binding statement (keyVersion, binding, signingPublicKey, " +
                "signingAlgorithm) when it holds one. Used by the HolderKeyRenderer to auto-fill the " +
                "cross-node submission key field. Public material only — never a private key. " +
                "404 when no wallet resolves for the caller (indistinguishable from non-existence).")
            .Produces<HolderKeysResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/exists", WalletExists)
            .WithName("CitizenWalletExists")
            .WithSummary("Does the signed-in citizen have a wallet?")
            .WithDescription(
                "Feature 149. Reports whether a wallet resolves for the caller so the Citizen " +
                "Wallet PWA's pairing takeover can route a walletless citizen to web wallet " +
                "creation instead of dead-ending at the device-enrol 404. ALWAYS returns 200 " +
                "with an explicit boolean for an authenticated consumer (no 401/404 ambiguity); " +
                "an unauthenticated or non-consumer caller is rejected at the audience gate. " +
                "Carries a boolean only — never a wallet address or other PII.")
            .Produces<WalletExistsResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapPost("/devices/renew-delegation", RenewDelegation)
            .WithName("RenewCitizenDeviceDelegation")
            .WithSummary("Renew the device delegation credential")
            .WithDescription(
                "Idempotent re-issuance of the holder→device delegation, signed by " +
                "the citizen's holder key. Wallets call this when their current " +
                "delegation is approaching expiry (within 30 days). Returns 404 if " +
                "the device is unknown or not owned by the caller.")
            .Produces<DelegationRenewalResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/sync", SyncCredentials)
            .WithName("SyncCitizenWallet")
            .WithSummary("Pull credential and delegation deltas since the last sync")
            .WithDescription(
                "Returns adds/revokes/replacements since the supplied opaque cursor. " +
                "Omit the cursor on first sync. Cursors older than 30 days return 410 — " +
                "the wallet should fall back to GET /credentials.")
            .Produces<SyncResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status410Gone);

        group.MapDelete("/devices/{deviceId:guid}", RevokeDevice)
            .WithName("RevokeCitizenDevice")
            .WithSummary("Revoke a citizen wallet device (PWA-initiated)")
            .WithDescription(
                "Looks up the device on the Tenant Service, flips the citizen-devices " +
                "status-list bit, broadcasts the SignalR DeviceRevoked event to the user's " +
                "group, and marks the Tenant row revoked via the existing service-to-service " +
                "channel. Returns 404 when the device does not exist or is not owned by the " +
                "caller (intentionally indistinguishable to avoid leaking device existence).")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/devices", ListDevices)
            .WithName("ListCitizenDevices")
            .WithSummary("List the authenticated citizen's enrolled wallet devices")
            .WithDescription(
                "Mirror of GET /api/v1/me/devices for the wallet PWA. Proxies through " +
                "to the Tenant Service via service-to-service auth so the PWA only ever " +
                "talks to the Wallet Service for citizen-wallet operations.")
            .Produces<DeviceListResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapPut("/devices/{deviceId:guid}/label", UpdateDeviceLabel)
            .WithName("UpdateCitizenDeviceLabel")
            .WithSummary("Rename a citizen wallet device")
            .WithDescription(
                "Updates the citizen-visible device label (1..120 chars). 404 when " +
                "the device does not exist or is not owned by the caller.")
            .Produces(StatusCodes.Status204NoContent)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        group.MapPost("/presentations/log", ReportPresentationLog)
            .WithName("ReportCitizenPresentationLog")
            .WithSummary("Report presentations the wallet has made (US5)")
            .WithDescription(
                "Accepts a batch of presentation-log entries the wallet recorded locally " +
                "and reports them to the platform so the citizen's cross-device history is " +
                "filled. Returns 202 Accepted immediately; dedupe (per entry id, 24h) " +
                "and forwarding happen off the request path. Wallets may re-report the same " +
                "entry safely — duplicates are absorbed by the entry-id dedupe.")
            .Produces(StatusCodes.Status202Accepted)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapPost("/presentations/sign-kb", SignKbJwt)
            .WithName("SignCitizenKbJwt")
            .WithSummary("Sign a KB-JWT signing input with the caller's holder key (server custody)")
            .WithDescription(
                "#1195 Phase 2 (Task 6a). Signs the supplied compact JWS signing input " +
                "(base64url(header).base64url(payload)) with the AUTHENTICATED citizen's slot-108 " +
                "holder key, so the wallet PWA can present a holder-cnf credential (e.g. the " +
                "AssuredIdentityCredential root) without the holder private key ever leaving " +
                "server custody. The decoded header MUST carry typ 'kb+jwt' — the endpoint " +
                "refuses to sign anything else (the same key signs device delegations, so it " +
                "must never act as a general-purpose signing oracle). The header alg must match " +
                "the holder key's real algorithm; a mismatch is a named 400, never a signature " +
                "that silently fails downstream verification. The signing wallet is resolved " +
                "from the JWT only — the body carries no wallet address. Rate-limited (Strict).")
            .Produces<KbJwtSignResponse>(StatusCodes.Status200OK)
            .ProducesValidationProblem()
            .Produces(StatusCodes.Status401Unauthorized)
            .Produces(StatusCodes.Status404NotFound);

        group.MapGet("/presentations", ListPresentations)
            .WithName("ListCitizenPresentations")
            .WithSummary("List the citizen's presentation history (US5)")
            .WithDescription(
                "Returns every presentation the authenticated citizen has reported, from " +
                "any of their devices, newest-first. Backs the PWA Activity page's " +
                "cross-device history. Returns an empty list (never 404) when there is no " +
                "history. Carries disclosed claim names only — never values.")
            .Produces<PresentationHistoryResponse>(StatusCodes.Status200OK)
            .Produces(StatusCodes.Status401Unauthorized);

        group.MapDelete("/presentations/{id:guid}", DeletePresentation)
            .WithName("DeleteCitizenPresentation")
            .WithSummary("Delete a presentation from the citizen's history (US5)")
            .WithDescription(
                "Server-authoritative delete: removes the entry from the citizen's history " +
                "across all their devices. Idempotent. A delete targeting another citizen's " +
                "entry, or a non-existent entry, returns 204 — indistinguishable from success, " +
                "to avoid leaking existence. Does not affect the verifier's own records " +
                "(there is no register/ledger record for these presentations).")
            .Produces(StatusCodes.Status204NoContent)
            .Produces(StatusCodes.Status401Unauthorized);

        return app;
    }

    private static async Task<IResult> ListPresentations(
        HttpContext context,
        ICitizenPresentationStore store,
        CancellationToken ct)
    {
        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;
        if (platformUserId is null) return Results.Unauthorized();

        var entries = await store.ListAsync(platformUserId.Value, ct);
        return Results.Ok(new PresentationHistoryResponse { Entries = entries });
    }

    private static async Task<IResult> DeletePresentation(
        Guid id,
        HttpContext context,
        ICitizenPresentationStore store,
        CancellationToken ct)
    {
        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;
        if (platformUserId is null) return Results.Unauthorized();

        // Idempotent + cross-user-indistinguishable: always 204 regardless of whether
        // a row was removed. DeleteAsync is already scoped to the caller's platform user.
        await store.DeleteAsync(platformUserId.Value, id, ct);
        return Results.NoContent();
    }

    /// <summary>
    /// #1195 Phase 2 (Task 6a) — server-custody KB-JWT signing. Signs the ASCII bytes of the
    /// supplied compact JWS signing input with the authenticated caller's slot-108 holder key
    /// (<see cref="IHolderKeyService.SignAsync"/>). Security invariants: (1) the signing wallet is
    /// resolved from the caller's JWT only — the body has no wallet field; (2) only a
    /// <c>typ: "kb+jwt"</c> header is ever signed (oracle guard — the same key signs device
    /// delegation credentials); (3) a header <c>alg</c> that cannot match the holder key's real
    /// algorithm is a named 400 (never-silent: an unusable signature would otherwise surface as an
    /// inexplicable downstream verification failure).
    /// </summary>
    private static async Task<IResult> SignKbJwt(
        [FromBody] KbJwtSignRequest request,
        HttpContext context,
        IValidator<KbJwtSignRequest> validator,
        IHolderKeyService holderKeys,
        IWalletRepository walletRepository,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return Results.ValidationProblem(validation.ToDictionary());
        }

        if (!TryReadKbJwtHeaderAlg(request.SigningInput, out var headerAlg, out var refusal))
        {
            return Results.Problem(
                title: "Not a KB-JWT signing input",
                detail: refusal,
                statusCode: StatusCodes.Status400BadRequest);
        }

        var (platformUserId, citizenWallet, _) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null) return Results.Unauthorized();

        try
        {
            var (signature, algorithm) = await holderKeys.SignAsync(
                citizenWallet, Encoding.ASCII.GetBytes(request.SigningInput), ct);

            var joseAlg = ToJoseAlgorithm(algorithm);
            if (!string.Equals(headerAlg, joseAlg, StringComparison.Ordinal))
            {
                logger.LogWarning(
                    "KB-JWT sign refused for wallet {Wallet}: header alg {HeaderAlg} does not match holder key alg {KeyAlg}",
                    citizenWallet, headerAlg, joseAlg);
                return Results.Problem(
                    title: "KB-JWT alg mismatch",
                    detail: $"The KB-JWT header declares alg '{headerAlg}' but the holder key signs '{joseAlg}'. " +
                            "Build the header with the holder JWK's algorithm (EC P-256 → ES256, OKP Ed25519 → EdDSA).",
                    statusCode: StatusCodes.Status400BadRequest);
            }

            return Results.Ok(new KbJwtSignResponse
            {
                Signature = Base64Url.EncodeToString(signature),
                Algorithm = joseAlg
            });
        }
        catch (KeyNotFoundException)
        {
            // No wallet resolvable for the caller — 404, indistinguishable from
            // non-existence (matches the rest of the citizen surface).
            return Results.NotFound();
        }
        catch (NotSupportedException ex)
        {
            logger.LogWarning(ex,
                "KB-JWT sign for wallet {Wallet} rejected — unsupported holder key algorithm.", citizenWallet);
            return Results.Problem(
                title: "Unsupported holder key algorithm",
                detail: ex.Message,
                statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>
    /// Decode the header segment of a compact JWS signing input and enforce the KB-JWT oracle
    /// guard: <c>typ</c> MUST be <c>"kb+jwt"</c> and <c>alg</c> MUST be present. Returns the
    /// declared <c>alg</c> on success; a human-readable refusal reason otherwise.
    /// </summary>
    private static bool TryReadKbJwtHeaderAlg(string signingInput, out string headerAlg, out string refusal)
    {
        headerAlg = string.Empty;
        refusal = string.Empty;

        var dot = signingInput.IndexOf('.');
        if (dot <= 0 || dot == signingInput.Length - 1 || signingInput.IndexOf('.', dot + 1) >= 0)
        {
            refusal = "SigningInput must be exactly base64url(header).base64url(payload).";
            return false;
        }

        try
        {
            using var header = JsonDocument.Parse(Base64Url.DecodeFromChars(signingInput.AsSpan(0, dot)));
            var root = header.RootElement;

            if (!root.TryGetProperty("typ", out var typ) || typ.ValueKind != JsonValueKind.String ||
                !string.Equals(typ.GetString(), "kb+jwt", StringComparison.Ordinal))
            {
                refusal = "The header typ must be 'kb+jwt' — this endpoint signs Key Binding JWTs only.";
                return false;
            }

            if (!root.TryGetProperty("alg", out var alg) || alg.ValueKind != JsonValueKind.String ||
                string.IsNullOrEmpty(alg.GetString()))
            {
                refusal = "The header must declare alg.";
                return false;
            }

            headerAlg = alg.GetString()!;
            return true;
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            refusal = "The header segment does not decode to JSON.";
            return false;
        }
    }

    /// <summary>
    /// Normalise a wallet-style algorithm name (what <see cref="IHolderKeyService.SignAsync"/>
    /// returns, e.g. <c>ED25519</c>) to the JOSE identifier used in JWS headers. Token sets mirror
    /// <c>HolderKeyService</c>'s own JWK-building dispatch.
    /// </summary>
    private static string ToJoseAlgorithm(string walletAlgorithm) =>
        walletAlgorithm.ToUpperInvariant() switch
        {
            "ED25519" or "EDDSA" => "EdDSA",
            "ES256" or "P-256" or "P256" or "NIST-P256" or "NISTP256" or "ECDSA-P256" or "SECP256R1" => "ES256",
            _ => throw new NotSupportedException(
                $"Holder key algorithm '{walletAlgorithm}' has no JOSE mapping (only Ed25519 and P-256 are supported).")
        };

    private static async Task<IResult> ReportPresentationLog(
        [FromBody] PresentationLogReportRequest request,
        HttpContext context,
        IValidator<PresentationLogReportRequest> validator,
        IServiceScopeFactory scopeFactory,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return Results.ValidationProblem(validation.ToDictionary());
        }

        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;
        if (platformUserId is null) return Results.Unauthorized();

        var uid = platformUserId.Value;
        var entries = request.Entries;

        // Dispatch dedupe + forward off the request path so the wallet gets a fast
        // 202 and is not blocked on downstream forwarding. Own DI scope (the
        // reporter is scoped); CancellationToken.None so a client disconnect does
        // not abort the forward mid-batch.
        _ = Task.Run(async () =>
        {
            using var scope = scopeFactory.CreateScope();
            var reporter = scope.ServiceProvider.GetRequiredService<ICitizenPresentationLogReporter>();
            try
            {
                var accepted = await reporter.ReportAsync(uid, entries, CancellationToken.None);
                logger.LogInformation(
                    "Presentation-log report processed platformUser={PlatformUserId} reported={Reported} accepted={Accepted}",
                    uid, entries.Count, accepted);
            }
            catch (Exception ex)
            {
                logger.LogError(ex,
                    "Presentation-log report failed platformUser={PlatformUserId} reported={Reported}",
                    uid, entries.Count);
            }
        });

        return Results.Accepted();
    }

    private static async Task<IResult> ListDevices(
        HttpContext context,
        IPlatformUserDeviceClient deviceClient,
        CancellationToken ct)
    {
        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;
        if (platformUserId is null) return Results.Unauthorized();

        var devices = await deviceClient.ListAsync(platformUserId.Value, ct);
        var summaries = devices.Select(d => new DeviceSummary
        {
            DeviceId = d.DeviceId,
            Label = d.Label,
            Platform = d.Platform,
            Status = string.Equals(d.Status, "Revoked", StringComparison.OrdinalIgnoreCase)
                ? DeviceStatus.Revoked
                : DeviceStatus.Active,
            EnrolledAt = d.EnrolledAt,
            DelegationExpiresAt = d.DelegationExpiresAt
        }).ToList();

        return Results.Ok(new DeviceListResponse { Devices = summaries });
    }

    private static async Task<IResult> UpdateDeviceLabel(
        Guid deviceId,
        [FromBody] DeviceLabelUpdateRequest request,
        HttpContext context,
        IPlatformUserDeviceClient deviceClient,
        CancellationToken ct)
    {
        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;
        if (platformUserId is null) return Results.Unauthorized();

        if (string.IsNullOrWhiteSpace(request.Label) || request.Label.Length > 120)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["label"] = ["Label must be 1..120 characters."]
            });
        }

        var ok = await deviceClient.UpdateLabelAsync(deviceId, platformUserId.Value, request.Label, ct);
        return ok ? Results.NoContent() : Results.NotFound();
    }

    private static async Task<IResult> RevokeDevice(
        Guid deviceId,
        HttpContext context,
        IPlatformUserDeviceClient deviceClient,
        IDeviceRevocationService revocation,
        Sorcha.Wallet.Service.Services.Implementation.ICitizenDeviceInboxWriter inboxWriter,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var callerPlatformUserId = await ResolvePlatformUserIdAsync(context, ct);
        Guid? organizationId = Guid.TryParse(context.User.FindFirstValue(TokenClaimConstants.OrgId), out var oid) ? oid : null;
        if (callerPlatformUserId is null || organizationId is null)
        {
            return Results.Unauthorized();
        }

        // Device registry + revocation are keyed on the bare Guid (outside the #1709 typed boundary);
        // the typed value is kept for the inbox write below.
        Guid? platformUserId = callerPlatformUserId.Value.Value;
        var device = await deviceClient.GetByIdAsync(deviceId, platformUserId.Value, ct);
        if (device is null)
        {
            return Results.NotFound();
        }

        await revocation.RevokeAsync(
            organizationId.Value,
            device.StatusListId,
            device.StatusListIndex,
            deviceId,
            platformUserId.Value,
            ct);

        var tenantOk = await deviceClient.RevokeAsync(deviceId, platformUserId.Value, ct);
        if (!tenantOk)
        {
            // Wallet side already revoked; Tenant lookup said the device exists but
            // the revoke endpoint reported 404. Possible race (concurrent revoke
            // from the web UI) — log and report success since the desired end-state
            // is achieved.
            logger.LogWarning(
                "PWA-initiated revoke: Tenant returned 404 on RevokeAsync for deviceId={DeviceId} " +
                "(platformUser={PlatformUserId}) after a successful GetByIdAsync — concurrent revoke?",
                deviceId, platformUserId);
        }

        // Phase 2c of the Snackbar retirement — drop a durable Category=Security
        // inbox entry on the citizen. Fail-safe: writer catches transport errors.
        // Idempotent on (platformUserId, deviceId) so concurrent revokes from
        // web + PWA produce a single inbox entry.
        await inboxWriter.WriteDeviceRevokedAsync(
            platformUserId: callerPlatformUserId.Value,
            deviceId: deviceId,
            deviceLabel: device.Label,
            ct: ct).ConfigureAwait(false);

        return Results.NoContent();
    }

    private static async Task<IResult> RenewDelegation(
        [FromBody] DelegationRenewalRequest request,
        HttpContext context,
        IDelegationRenewalService renewal,
        IWalletRepository walletRepository,
        CancellationToken ct)
    {
        var (platformUserId, citizenWallet, organizationId) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null || organizationId is null)
        {
            return Results.Unauthorized();
        }

        if (request.DeviceId == Guid.Empty)
        {
            return Results.ValidationProblem(new Dictionary<string, string[]>
            {
                ["deviceId"] = new[] { "deviceId is required." }
            });
        }

        var response = await renewal.RenewAsync(
            request.DeviceId, platformUserId.Value, citizenWallet, organizationId.Value, ct);

        return response is null
            ? Results.NotFound()
            : Results.Ok(response);
    }

    private static async Task<IResult> ListCredentials(
        HttpContext context,
        ICitizenSyncService sync,
        IHolderKeyService holderKeys,
        IWalletRepository walletRepository,
        CancellationToken ct)
    {
        var (platformUserId, citizenWallet, _) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null) return Results.Unauthorized();

        var holderKeyId = await holderKeys.GetHolderJwkThumbprintAsync(citizenWallet, ct);
        var snapshot = await sync.ListAllCredentialsAsync(platformUserId.Value, holderKeyId, ct);
        return Results.Ok(snapshot);
    }

    private static async Task<IResult> WalletExists(
        HttpContext context,
        IWalletRepository walletRepository,
        CancellationToken ct)
    {
        var (_, walletAddress, _) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        return Results.Ok(new WalletExistsResponse { HasWallet = walletAddress is not null });
    }

    private static async Task<IResult> GetHolderKeys(
        HttpContext context,
        IHolderKeyService holderKeys,
        IWalletRepository walletRepository,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var (platformUserId, citizenWallet, _) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null) return Results.Unauthorized();

        try
        {
            var keys = await holderKeys.GetDeliveryKeysAsync(citizenWallet, ct);
            return Results.Ok(HolderKeysResponse.From(keys));
        }
        catch (KeyNotFoundException)
        {
            // No wallet / public key resolvable for the caller — 404, indistinguishable
            // from non-existence (matches the rest of the citizen surface).
            return Results.NotFound();
        }
        catch (NotSupportedException ex)
        {
            logger.LogWarning(ex,
                "Holder-keys request for wallet {Wallet} rejected — unsupported delivery algorithm.",
                citizenWallet);
            return Results.NotFound();
        }
    }

    private static async Task<IResult> SyncCredentials(
        HttpContext context,
        [FromQuery] string? since,
        ICitizenSyncService sync,
        IHolderKeyService holderKeys,
        IWalletRepository walletRepository,
        CancellationToken ct)
    {
        var (platformUserId, citizenWallet, _) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null) return Results.Unauthorized();

        var holderKeyId = await holderKeys.GetHolderJwkThumbprintAsync(citizenWallet, ct);
        var delta = await sync.ComposeDeltaAsync(platformUserId.Value, holderKeyId, since, ct);
        if (delta is null)
        {
            return Results.Problem(
                title: "Sync cursor expired",
                detail: "The supplied sync cursor is older than the maximum cursor age. " +
                        "Re-seed the cache via GET /api/v1/wallet/credentials.",
                statusCode: StatusCodes.Status410Gone);
        }
        return Results.Ok(delta);
    }

    /// <summary>SignalR client method name for the device-enrolled broadcast (Feature 128).</summary>
    public const string DeviceEnrolledEvent = "DeviceEnrolled";

    private static async Task<IResult> EnrolDevice(
        [FromBody] DeviceEnrolmentRequest request,
        HttpContext context,
        IValidator<DeviceEnrolmentRequest> validator,
        IHolderKeyService holderKeys,
        IDeviceDelegationIssuer issuer,
        IOrgStatusSigningWalletResolver orgWalletResolver,
        IPlatformUserDeviceClient deviceClient,
        IHolderAddressLookup holderAddressLookup,
        IWalletRepository walletRepository,
        Microsoft.AspNetCore.SignalR.IHubContext<Sorcha.Wallet.Service.Hubs.WalletHub> hub,
        ILogger<Program> logger,
        CancellationToken ct)
    {
        var validation = await validator.ValidateAsync(request, ct);
        if (!validation.IsValid)
        {
            return Results.ValidationProblem(validation.ToDictionary());
        }

        var (platformUserId, citizenWallet, organizationId) = await ResolveCitizenContextAsync(context, walletRepository, ct);
        if (platformUserId is null || citizenWallet is null || organizationId is null)
        {
            return Results.Unauthorized();
        }

        // Feature 114 US4 — pin the citizen holder wallet address ↔ PlatformUserId
        // mapping the moment both are available together (the citizen's JWT carries
        // both at enrolment time but neither flows to InboundCredentialDetector).
        // Idempotent on retry.
        await holderAddressLookup.RegisterAsync(citizenWallet, platformUserId.Value, ct);

        var orgSigningWallet = await orgWalletResolver.ResolveAsync(organizationId.Value, ct);

        var delegation = await issuer.IssueAsync(
            platformUserId.Value,
            citizenWallet,
            organizationId.Value,
            orgSigningWallet,
            request.DevicePublicJwk,
            request.DeviceLabel,
            request.Platform,
            ct);

        var deviceJwkJson = System.Text.Json.JsonSerializer.Serialize(request.DevicePublicJwk);
        if (deviceJwkJson.Length > 512)
        {
            return Results.Problem(
                title: "Device JWK too large",
                detail: "Canonical JWK JSON must be ≤ 512 characters.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        var deviceThumbprint = ComputeEcThumbprint(request.DevicePublicJwk);

        try
        {
            var registered = await deviceClient.RegisterAsync(
                platformUserId.Value,
                request.DeviceLabel,
                deviceThumbprint,
                deviceJwkJson,
                request.Platform,
                request.UserAgent,
                delegation.ExpiresAt,
                delegation.Jti,
                delegation.StatusListId,
                delegation.StatusListIndex,
                ct);

            logger.LogInformation(
                "Citizen device enrolled platformUser={PlatformUserId} deviceId={DeviceId} jti={Jti}",
                platformUserId, registered.DeviceId, delegation.Jti);

            // Feature 128 FR-014 — broadcast device-enrolled on the citizen's
            // hub group so any PWA instance the citizen has open (e.g. an
            // unpaired sibling tab in the takeover state) dismisses its
            // takeover without waiting on the next natural probe refresh.
            // Failure here is non-fatal — the registration succeeded; missing
            // the push only widens the dismissal window.
            try
            {
                var group = Sorcha.Wallet.Service.Hubs.WalletHubGroups.CitizenWallet(platformUserId.Value);
                await hub.Clients.Group(group).SendAsync(DeviceEnrolledEvent, registered.DeviceId, ct);
            }
            catch (Exception hubEx)
            {
                logger.LogWarning(hubEx,
                    "DeviceEnrolled hub broadcast failed for platformUser={PlatformUserId} deviceId={DeviceId} — registration succeeded",
                    platformUserId, registered.DeviceId);
            }

            return Results.Ok(new DeviceEnrolmentResponse
            {
                DeviceId = registered.DeviceId,
                DelegationCredential = delegation.CompactJwt,
                HolderPublicJwk = ParseHolderJwk(delegation.HolderPublicJwk),
                StatusListUri = delegation.StatusListUri,
                StatusListIndex = delegation.StatusListIndex,
                DelegationExpiresAt = delegation.ExpiresAt
            });
        }
        catch (HttpRequestException ex)
        {
            logger.LogError(ex, "Tenant Service rejected device registration for platformUser {PlatformUserId}", platformUserId);
            return Results.Problem(
                title: "Device registration failed",
                detail: "The platform device registry rejected the request.",
                statusCode: StatusCodes.Status502BadGateway);
        }
    }

    private static (Guid? platformUserId, string? walletAddress, Guid? organizationId) ResolveCitizenContext(ClaimsPrincipal user)
    {
        // Only reads the platform_user_id claim — no sub fallback here (sub is the org-scoped
        // UserIdentity.Id, not the cross-org PlatformUser.Id). Callers that need registry-backed
        // recovery for legacy tokens must use ResolvePlatformUserIdAsync instead.
        Guid? platformUserId = Guid.TryParse(user.FindFirstValue(TokenClaimConstants.PlatformUserId), out var pid) ? pid : null;

        var walletAddress = user.FindFirstValue("wallet_address");
        if (string.IsNullOrWhiteSpace(walletAddress)) walletAddress = null;

        Guid? organizationId = Guid.TryParse(user.FindFirstValue(TokenClaimConstants.OrgId), out var oid) ? oid : null;

        return (platformUserId, walletAddress, organizationId);
    }

    /// <summary>
    /// Resolves the citizen's stable platform identity from the bearer token using three-step
    /// precedence (Feature 165): (1) <c>platform_user_id</c> claim; (2) <c>sub</c> →
    /// identity-registry lookup via <see cref="IPlatformInboxClient.ResolvePlatformUserIdAsync"/>
    /// (legacy/degraded-token recovery); (3) <c>null</c> — unidentifiable principal.
    /// Emits a structured-log breadcrumb on step 2 so degraded traffic is observable.
    /// </summary>
    private static async Task<PlatformUserId?> ResolvePlatformUserIdAsync(HttpContext context, CancellationToken ct)
    {
        // Step 1: platform_user_id claim (common path — no I/O)
        if (context.User.GetPlatformUserId() is { } pid)
            return pid;

        // Step 2: sub → identity registry (legacy/degraded-token recovery). #1709 — typed, so the
        // `sub` value can only be RESOLVED to a PlatformUserId, never used as one.
        if (context.User.GetUserIdentityId() is not { } userIdentityId) return null;

        var inboxClient = context.RequestServices.GetRequiredService<IPlatformInboxClient>();
        var recovered = await inboxClient.ResolvePlatformUserIdAsync(userIdentityId, ct);

        if (recovered.HasValue)
        {
            context.RequestServices.GetRequiredService<ILogger<Program>>()
                .LogDebug(
                    "Legacy consumer token lacked {Claim}; recovered PlatformUserId {PlatformUserId} for sub {Sub} via identity registry",
                    TokenClaimConstants.PlatformUserId, recovered.Value, userIdentityId);
        }

        return recovered;
    }

    /// <summary>
    /// Resolves the citizen context, falling back to a wallet-by-owner lookup when the JWT carries
    /// no <c>wallet_address</c> claim. Feature 136 strips <c>wallet_address</c> from consumer-tier
    /// tokens (wallet binding is a platform-privilege marker), but every citizen-wallet surface here
    /// is consumer-tier — so without this fallback the wallet address is never resolvable for a real
    /// citizen. The citizen's wallet is owned by their identity (<see cref="ClaimTypes.NameIdentifier"/>
    /// = the <c>sub</c> claim, the same owner <c>CreateWallet</c> stamps), scoped to the token's
    /// tenant (<c>"default"</c> for public-org citizens). The active wallet (oldest first) is chosen.
    /// Uses the hardened three-step platform-user-id resolution (Feature 165).
    /// </summary>
    private static async Task<(Guid? platformUserId, string? walletAddress, Guid? organizationId)> ResolveCitizenContextAsync(
        HttpContext context, IWalletRepository walletRepository, CancellationToken ct)
    {
        var platformUserId = (await ResolvePlatformUserIdAsync(context, ct))?.Value;

        var walletAddress = context.User.FindFirstValue("wallet_address");
        if (string.IsNullOrWhiteSpace(walletAddress)) walletAddress = null;

        Guid? organizationId = Guid.TryParse(context.User.FindFirstValue(TokenClaimConstants.OrgId), out var oid) ? oid : null;

        if (string.IsNullOrWhiteSpace(walletAddress))
        {
            // Wallet ownership keying alignment (cleanup of the Smell-1 architectural
            // inconsistency): post-#878 WalletEndpoints.GetCurrentUser prefers
            // platform_user_id when minting Wallets.Owner, so new citizen wallets land
            // with Owner=PlatformUser.Id. Legacy wallets created pre-#878 still carry
            // Owner=UserIdentity.Id (= sub). Try the new key first, then fall back to
            // the legacy key — both eras coexist forever for any wallet that was on
            // disk before the cutover.
            var platformOwner = platformUserId?.ToString();
            var legacyOwner = context.User.FindFirstValue(ClaimTypes.NameIdentifier) ?? context.User.FindFirstValue("sub");
            var tenant = context.User.FindFirstValue("tenant") ?? "default";

            Sorcha.Wallet.Core.Domain.Entities.Wallet? chosen = null;
            foreach (var candidate in new[] { platformOwner, legacyOwner })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var owned = await walletRepository.GetByOwnerAsync(candidate, tenant, ct);
                chosen = owned
                    .OrderByDescending(w => w.Status == WalletStatus.Active)
                    .ThenBy(w => w.CreatedAt)
                    .FirstOrDefault();
                if (chosen is not null) break;
            }
            walletAddress = chosen?.Address;
        }

        return (platformUserId, walletAddress, organizationId);
    }

    /// <summary>
    /// Resolves the citizen context, falling back to a wallet-by-owner lookup when the JWT carries
    /// no <c>wallet_address</c> claim. Feature 136 strips <c>wallet_address</c> from consumer-tier
    /// tokens (wallet binding is a platform-privilege marker), but every citizen-wallet surface here
    /// is consumer-tier — so without this fallback the wallet address is never resolvable for a real
    /// citizen. The citizen's wallet is owned by their identity (<see cref="ClaimTypes.NameIdentifier"/>
    /// = the <c>sub</c> claim, the same owner <c>CreateWallet</c> stamps), scoped to the token's
    /// tenant (<c>"default"</c> for public-org citizens). The active wallet (oldest first) is chosen.
    /// </summary>
    internal static async Task<(Guid? platformUserId, string? walletAddress, Guid? organizationId)> ResolveCitizenContextAsync(
        ClaimsPrincipal user, IWalletRepository walletRepository, CancellationToken ct)
    {
        var (platformUserId, walletAddress, organizationId) = ResolveCitizenContext(user);

        if (string.IsNullOrWhiteSpace(walletAddress))
        {
            var platformOwner = platformUserId?.ToString();
            var legacyOwner = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
            var tenant = user.FindFirstValue("tenant") ?? "default";

            Sorcha.Wallet.Core.Domain.Entities.Wallet? chosen = null;
            foreach (var candidate in new[] { platformOwner, legacyOwner })
            {
                if (string.IsNullOrWhiteSpace(candidate)) continue;
                var owned = await walletRepository.GetByOwnerAsync(candidate, tenant, ct);
                chosen = owned
                    .OrderByDescending(w => w.Status == WalletStatus.Active)
                    .ThenBy(w => w.CreatedAt)
                    .FirstOrDefault();
                if (chosen is not null) break;
            }
            walletAddress = chosen?.Address;
        }

        return (platformUserId, walletAddress, organizationId);
    }

    private static EcP256PublicJwk ParseHolderJwk(System.Text.Json.JsonElement jwk)
    {
        return new EcP256PublicJwk
        {
            Kty = jwk.GetProperty("kty").GetString() ?? "EC",
            Crv = jwk.GetProperty("crv").GetString() ?? "P-256",
            X = jwk.GetProperty("x").GetString() ?? string.Empty,
            Y = jwk.TryGetProperty("y", out var y) ? y.GetString() ?? string.Empty : string.Empty
        };
    }

    private static string ComputeEcThumbprint(EcP256PublicJwk jwk)
    {
        var canonical = $"{{\"crv\":\"{jwk.Crv}\",\"kty\":\"{jwk.Kty}\",\"x\":\"{jwk.X}\",\"y\":\"{jwk.Y}\"}}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(canonical));
        return System.Buffers.Text.Base64Url.EncodeToString(hash);
    }
}

/// <summary>
/// Feature 137 — response of <c>GET /api/v1/wallet/holder-keys</c>. The citizen's public delivery
/// keys for a cross-node credential round-trip. Public material only — never a private key.
/// Contract: <c>specs/137-cross-node-submission/contracts/holder-keys-endpoint.openapi.yaml</c>.
/// </summary>
public sealed class HolderKeysResponse
{
    /// <summary>Slot-108 holder public JWK for the SD-JWT <c>cnf</c> binding.</summary>
    public required System.Text.Json.JsonElement HolderJwk { get; init; }

    /// <summary>Base64 public key used to wrap the on-register AEAD envelope.</summary>
    public required string EncryptionPublicKey { get; init; }

    /// <summary>
    /// Delivery algorithm: <c>ML-KEM-768</c> (the wallet's bound envelope-encryption key, SEC-016), or
    /// <c>ED25519</c> / <c>NISTP256</c> (legacy: the wallet's signing key, for a wallet without one).
    /// </summary>
    public required string Algorithm { get; init; }

    /// <summary>The citizen's resolved wallet address.</summary>
    public required string WalletAddress { get; init; }

    /// <summary>Envelope key version. ML-KEM only; omitted otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public int? KeyVersion { get; init; }

    /// <summary>Base64 key-binding signature over the envelope key. ML-KEM only; omitted otherwise.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? Binding { get; init; }

    /// <summary>Base64 signing public key that made the binding (the wallet's own). ML-KEM only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SigningPublicKey { get; init; }

    /// <summary>Canonical algorithm of the binding's signing key. ML-KEM only.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? SigningAlgorithm { get; init; }

    /// <summary>The wire answer for a citizen's delivery keys (the one mapping the endpoint uses).</summary>
    public static HolderKeysResponse From(Sorcha.Wallet.Service.Services.Interfaces.CitizenHolderDeliveryKeys keys) => new()
    {
        HolderJwk = keys.HolderJwk,
        EncryptionPublicKey = keys.EncryptionPublicKey,
        Algorithm = keys.Algorithm,
        WalletAddress = keys.WalletAddress,
        KeyVersion = keys.KeyVersion,
        Binding = keys.Binding,
        SigningPublicKey = keys.SigningPublicKey,
        SigningAlgorithm = keys.SigningAlgorithm
    };
}
