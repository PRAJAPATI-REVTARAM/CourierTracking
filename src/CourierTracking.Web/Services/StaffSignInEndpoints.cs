using System.Diagnostics;
using System.Security.Claims;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Auditing;
using CourierTracking.Infrastructure.Identity;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Identity;

namespace CourierTracking.Web.Services;

/// <summary>
/// Staff sign-in for the portal: password, then (when the account uses it) a code from the authenticator app.
/// <para>
/// After a correct password the person is not signed in yet: Identity's short-lived two-factor cookie (5 minutes) remembers
/// who passed the password step, and /auth/login/mfa completes the sign-in. Wrong codes count towards the same lockout as
/// wrong passwords. Every outcome is written to the audit log.
/// </para>
/// </summary>
public static class StaffSignInEndpoints
{
    public const string ApiTokenClaim = "courier_api_token";

    public static IEndpointRouteBuilder MapStaffSignIn(this IEndpointRouteBuilder app)
    {
        app.MapPost("/auth/login", async (HttpContext ctx, SignInManager<AppUser> signIn, UserManager<AppUser> users, MfaService mfa, AuditTrail audit, IAntiforgery antiforgery) =>
        {
            // The form is read by hand, so the antiforgery check is explicit: without it another site could sign a visitor
            // in to an account of the attacker's choosing (login CSRF).
            if (!await IsValidFormAsync(antiforgery, ctx)) return Results.Redirect("/login?expired=1");
            var form = await ctx.Request.ReadFormAsync();
            var email = form["email"].ToString().Trim();
            var password = form["password"].ToString();

            var user = await users.FindByEmailAsync(email);
            if (user is null)
            {
                // The attempted name is not stored: people sometimes type a password into the email field.
                await audit.SecurityAsync(AuditActions.SignInFailed, null, null, "Portal sign-in: unknown account");
                return Results.Redirect("/login?invalid=1");
            }
            var result = await signIn.CheckPasswordSignInAsync(user, password, lockoutOnFailure: true);
            if (!result.Succeeded)
            {
                await audit.SecurityAsync(result.IsLockedOut ? AuditActions.LockedOut : AuditActions.SignInFailed, user.Id, user.UserName,
                    result.IsLockedOut ? "Portal sign-in refused: account locked" : "Portal sign-in: wrong password");
                return Results.Redirect("/login?invalid=1");
            }

            if (await users.GetTwoFactorEnabledAsync(user))
            {
                // Same cookie and format as SignInManager uses internally: the user id in the Name claim.
                await ctx.SignInAsync(IdentityConstants.TwoFactorUserIdScheme, new ClaimsPrincipal(new ClaimsIdentity(
                    [new Claim(ClaimTypes.Name, user.Id), new Claim(ClaimTypes.AuthenticationMethod, "pwd")], IdentityConstants.TwoFactorUserIdScheme)));
                return Results.Redirect("/login/mfa");
            }
            return await CompleteAsync(ctx, user, signIn, users, mfa, audit, "Portal sign-in");
        }).DisableAntiforgery().RequireRateLimiting(LoginRateLimit.Policy);

        app.MapPost("/auth/login/mfa", async (HttpContext ctx, SignInManager<AppUser> signIn, UserManager<AppUser> users, MfaService mfa, AuditTrail audit, IAntiforgery antiforgery) =>
        {
            if (!await IsValidFormAsync(antiforgery, ctx)) return Results.Redirect("/login/mfa?expired=1");
            var user = await signIn.GetTwoFactorAuthenticationUserAsync();
            if (user is null) return Results.Redirect("/login?expired=1"); // the password step expired or never happened
            var form = await ctx.Request.ReadFormAsync();
            var check = await mfa.CheckAsync(user, form["code"].ToString());
            switch (check)
            {
                case MfaCheck.LockedOut:
                    await ctx.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
                    await audit.SecurityAsync(AuditActions.LockedOut, user.Id, user.UserName, "Portal sign-in refused: too many wrong verification codes");
                    return Results.Redirect("/login?invalid=1");
                case MfaCheck.Invalid:
                    await audit.SecurityAsync(AuditActions.MfaChallengeFailed, user.Id, user.UserName, "Portal sign-in: wrong verification code");
                    return Results.Redirect("/login/mfa?invalid=1");
                case MfaCheck.ValidRecoveryCode:
                    await audit.SecurityAsync(AuditActions.RecoveryCodeUsed, user.Id, user.UserName, "Portal sign-in with a recovery code");
                    break;
            }
            await ctx.SignOutAsync(IdentityConstants.TwoFactorUserIdScheme);
            return await CompleteAsync(ctx, user, signIn, users, mfa, audit, "Portal sign-in with two-step verification",
                check == MfaCheck.ValidRecoveryCode ? "/account/security?recovery=1" : null);
        }).DisableAntiforgery().RequireRateLimiting(LoginRateLimit.Policy);

        app.MapPost("/auth/logout", async (HttpContext ctx, SignInManager<AppUser> signIn, AuditTrail audit, IAntiforgery antiforgery) =>
        {
            if (!await IsValidFormAsync(antiforgery, ctx)) return Results.BadRequest();
            await audit.SecurityAsync(AuditActions.SignOut, null, null, "Portal sign-out");
            await signIn.SignOutAsync();
            return Results.Redirect("/");
        }).DisableAntiforgery().RequireAuthorization();

        return app;
    }

    private static async Task<IResult> CompleteAsync(HttpContext ctx, AppUser user, SignInManager<AppUser> signIn, UserManager<AppUser> users,
        MfaService mfa, AuditTrail audit, string summary, string? destinationOverride = null)
    {
        // The Web cookie carries an eight-hour API JWT claim. The scoped Refit token getter reads it from the active Blazor
        // circuit; the API independently validates the token.
        var roles = await users.GetRolesAsync(user);
        // A role that requires two-step verification, on an account without it: the portal shows only the setup page, and
        // the API token allows nothing but the account's own /me endpoints until it is done.
        var setupRequired = !await users.GetTwoFactorEnabledAsync(user) && await mfa.IsRequiredAsync(user);
        var serializedToken = ctx.RequestServices.GetRequiredService<ApiTokenFactory>()
            .CreateUserToken(user.Id, user.UserName ?? user.Email ?? user.Id, roles, await users.GetSecurityStampAsync(user), TimeSpan.FromHours(8), setupRequired);
        var claims = new List<Claim>
        {
            new(ApiTokenClaim, serializedToken, ClaimValueTypes.String),
            new(PortalClaims.DisplayName, string.IsNullOrWhiteSpace(user.DisplayName) ? user.UserName ?? user.Email ?? "" : user.DisplayName, ClaimValueTypes.String),
        };
        if (setupRequired) claims.Add(new Claim(PortalClaims.MfaSetupRequired, "true"));

        await signIn.SignOutAsync();
        await signIn.SignInWithClaimsAsync(user, isPersistent: false, claims);
        await audit.SecurityAsync(AuditActions.SignIn, user.Id, user.UserName, summary);

        // The theme saved on the account follows the user to this browser.
        if (ThemePreferences.IsValid(user.ThemePreference))
            ctx.Response.Cookies.Append(ThemePreference.CookieName, user.ThemePreference!, ThemePreference.CookieOptions(ctx.Request.IsHttps));
        if (setupRequired) return Results.Redirect("/account/security?required=1");
        if (destinationOverride is not null) return Results.Redirect(destinationOverride);
        // Administrators and branch managers land on the dashboard; other roles on their shipment queue.
        return Results.Redirect(roles.Contains("Admin") || roles.Contains("BranchManager") ? "/admin" : "/admin/shipments");
    }

    private static async Task<bool> IsValidFormAsync(IAntiforgery antiforgery, HttpContext ctx)
    {
        try { await antiforgery.ValidateRequestAsync(ctx); return true; }
        catch (AntiforgeryValidationException) { return false; }
    }
}

/// <summary>The audit actor for Web requests (sign-in endpoints, startup). Inside a Blazor circuit there is no request: "system".</summary>
public sealed class WebAuditActorAccessor(IHttpContextAccessor http) : IAuditActorAccessor
{
    public AuditActor Current
    {
        get
        {
            var context = http.HttpContext;
            if (context is null) return AuditActor.System;
            var signedIn = context.User.Identity?.IsAuthenticated == true;
            return new AuditActor(
                signedIn ? context.User.FindFirstValue(ClaimTypes.NameIdentifier) : null,
                signedIn ? context.User.FindFirstValue(ClaimTypes.Name) : null,
                context.Connection.RemoteIpAddress?.ToString(),
                Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);
        }
    }
}
