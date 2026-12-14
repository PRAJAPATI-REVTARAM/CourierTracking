using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Auditing;
using CourierTracking.Infrastructure.Identity;
using CourierTracking.Infrastructure.Queries;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>Endpoints about the signed-in user: their alerts and display preferences.</summary>
public static class MeEndpoints
{
    public static RouteGroupBuilder MapMeEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/me/alerts", async (AlertQueries alerts, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await alerts.ForAsync(scope, ct));
        }).WithSummary("Counts of work waiting for the signed-in user (exceptions, delays, failed attempts, pickups, cash, invoices), within their scope.");

        ops.MapGet("/me/preferences", async (AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
            var theme = await db.Users.Where(u => u.Id == userId).Select(u => u.ThemePreference).SingleOrDefaultAsync(ct);
            return TypedResults.Ok(new UserPreferencesDto(ThemePreferences.IsValid(theme) ? theme! : ThemePreferences.System));
        }).WithSummary("The signed-in user's display preferences (theme: light, dark or system).");

        ops.MapPut("/me/preferences", async (UpdatePreferencesRequest request, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (!ThemePreferences.IsValid(request.Theme))
                return EndpointResults.Invalid("theme", $"Use one of: {string.Join(", ", ThemePreferences.All)}.");
            var userId = user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub");
            // A display setting only: written directly, so it never clashes with an administrator editing the account.
            var updated = await db.Users.Where(u => u.Id == userId).ExecuteUpdateAsync(u => u.SetProperty(x => x.ThemePreference, request.Theme), ct);
            return updated == 0 ? Results.Unauthorized() : Results.NoContent();
        }).WithSummary("Save the signed-in user's theme, so it follows them to other browsers.");

        MapMfa(ops.MapGroup("/me/mfa").WithTags("Two-step verification"));
        return ops;
    }

    /// <summary>
    /// Two-step verification for the signed-in account. Turning it on or off ends the account's sessions (its security
    /// stamp changes), so the person signs in again, this time with a code.
    /// </summary>
    private static void MapMfa(RouteGroupBuilder mfa)
    {
        mfa.MapGet("/", async (UserManager<AppUser> users, MfaService service, ClaimsPrincipal principal) =>
            await users.GetUserAsync(principal) is { } user ? Results.Ok(await service.StatusAsync(user)) : Results.Unauthorized())
            .WithSummary("Whether two-step verification is on, how many recovery codes are left, and whether the account's role requires it.");

        mfa.MapPost("/setup", async (UserManager<AppUser> users, MfaService service, ClaimsPrincipal principal) =>
        {
            if (await users.GetUserAsync(principal) is not { } user) return Results.Unauthorized();
            return await service.BeginSetupAsync(user) is { } setup ? Results.Ok(setup)
                : EndpointResults.BadRequest("Two-step verification is already on. Turn it off first to move it to a new phone.");
        }).WithSummary("Start setup: a new secret for the authenticator app (shown as a QR code by the portal). Nothing changes until /enable.");

        mfa.MapPost("/enable", async (MfaCodeRequest request, UserManager<AppUser> users, MfaService service, AuditTrail audit, TokenRevocation tokens, ClaimsPrincipal principal, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(principal) is not { } user) return Results.Unauthorized();
            if (await service.EnableAsync(user, request.Code) is not { } codes)
            {
                await audit.SecurityAsync(AuditActions.MfaChallengeFailed, user.Id, user.UserName, "Wrong code while turning on two-step verification", ct: ct);
                return EndpointResults.Invalid("code", "That code is not right. Check the time on your phone and enter the current 6-digit code.");
            }
            tokens.Forget(user.Id); // the stamp changed: this account's current tokens stop working now, not when the cache expires
            await audit.SecurityAsync(AuditActions.MfaEnabled, user.Id, user.UserName, "Two-step verification turned on", ct: ct);
            return Results.Ok(new MfaRecoveryCodesDto(codes));
        }).WithSummary("Confirm the first code from the app. Returns 10 one-time recovery codes, shown only now.");

        mfa.MapPost("/disable", async (MfaCodeRequest request, UserManager<AppUser> users, MfaService service, AuditTrail audit, TokenRevocation tokens, ClaimsPrincipal principal, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(principal) is not { } user) return Results.Unauthorized();
            if (await service.IsRequiredAsync(user))
                return EndpointResults.BadRequest("Two-step verification is required for your role and cannot be turned off. An administrator can reset it if you lost your phone.");
            if (!await service.DisableAsync(user, request.Code))
            {
                await audit.SecurityAsync(AuditActions.MfaChallengeFailed, user.Id, user.UserName, "Wrong code while turning off two-step verification", ct: ct);
                return EndpointResults.Invalid("code", "That code is not right.");
            }
            tokens.Forget(user.Id);
            await audit.SecurityAsync(AuditActions.MfaDisabled, user.Id, user.UserName, "Two-step verification turned off", ct: ct);
            return Results.NoContent();
        }).WithSummary("Turn it off with a current code or a recovery code.");

        mfa.MapPost("/recovery-codes", async (MfaCodeRequest request, UserManager<AppUser> users, MfaService service, AuditTrail audit, ClaimsPrincipal principal, CancellationToken ct) =>
        {
            if (await users.GetUserAsync(principal) is not { } user) return Results.Unauthorized();
            if (await service.RegenerateRecoveryCodesAsync(user, request.Code) is not { } codes)
            {
                await audit.SecurityAsync(AuditActions.MfaChallengeFailed, user.Id, user.UserName, "Wrong code while replacing recovery codes", ct: ct);
                return EndpointResults.Invalid("code", "Enter the current 6-digit code from your authenticator app.");
            }
            await audit.SecurityAsync(AuditActions.RecoveryCodesGenerated, user.Id, user.UserName, "Recovery codes replaced; the old ones no longer work", ct: ct);
            return Results.Ok(new MfaRecoveryCodesDto(codes));
        }).WithSummary("Replace the recovery codes (the old ones stop working). Needs an authenticator code.");
    }
}
