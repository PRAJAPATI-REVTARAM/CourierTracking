using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Auditing;
using CourierTracking.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CourierTracking.Api.Endpoints;

/// <summary>
/// Token sign-in for API clients: POST /api/v1/auth/login, /refresh and /logout. Anonymous, rate-limited per client IP.
/// Failures return one generic 401 so callers cannot tell a wrong password from an unknown or locked account.
/// </summary>
internal static class AuthEndpoints
{
    public const string RateLimitPolicy = "api-auth";

    public static IEndpointRouteBuilder MapAuthEndpoints(this IEndpointRouteBuilder app)
    {
        var auth = app.MapGroup("/api/v1/auth").AllowAnonymous().RequireRateLimiting(RateLimitPolicy).WithTags("Authentication");

        auth.MapPost("/login", async (ApiLoginRequest? request, UserManager<AppUser> users, SignInManager<AppUser> signIn, MfaService mfa,
            ApiAccessTokenIssuer issuer, ApiRefreshTokenStore refreshTokens, IOptions<ApiAuthOptions> options, AuditTrail audit, HttpContext http, CancellationToken ct) =>
        {
            if (request is null || string.IsNullOrWhiteSpace(request.Email) || string.IsNullOrEmpty(request.Password))
                return EndpointResults.Invalid("credentials", "Email and password are required.");
            var user = await users.FindByEmailAsync(request.Email.Trim());
            if (user is null)
            {
                // The attempted name is not stored: people sometimes type a password into the email field.
                await audit.SecurityAsync(AuditActions.SignInFailed, null, null, "API sign-in: unknown account", ct: ct);
                return Unauthorized();
            }
            var check = await signIn.CheckPasswordSignInAsync(user, request.Password, lockoutOnFailure: true);
            if (!check.Succeeded)
            {
                await audit.SecurityAsync(check.IsLockedOut ? AuditActions.LockedOut : AuditActions.SignInFailed, user.Id, user.UserName,
                    check.IsLockedOut ? "API sign-in refused: account locked" : "API sign-in: wrong password", ct: ct);
                return Unauthorized();
            }
            if (await users.GetTwoFactorEnabledAsync(user))
            {
                // The password was right; the caller is told a code is needed (as a sign-in form would show the code step).
                if (string.IsNullOrWhiteSpace(request.Code)) return MfaRequired();
                var result = await mfa.CheckAsync(user, request.Code);
                if (result is MfaCheck.Invalid or MfaCheck.LockedOut)
                {
                    await audit.SecurityAsync(result == MfaCheck.LockedOut ? AuditActions.LockedOut : AuditActions.MfaChallengeFailed, user.Id, user.UserName,
                        "API sign-in: wrong verification code", ct: ct);
                    return Unauthorized();
                }
                if (result == MfaCheck.ValidRecoveryCode)
                    await audit.SecurityAsync(AuditActions.RecoveryCodeUsed, user.Id, user.UserName, "API sign-in with a recovery code", ct: ct);
            }
            else if (await mfa.IsRequiredAsync(user))
            {
                await audit.SecurityAsync(AuditActions.SignInFailed, user.Id, user.UserName, "API sign-in refused: two-step verification required but not set up", ct: ct);
                return TypedResults.Problem("Two-step verification is required for this account. Set it up in the staff portal (Account security) first.",
                    statusCode: StatusCodes.Status403Forbidden, title: "Two-step verification required");
            }
            var tokens = await IssueAsync(user, users, issuer, refreshTokens, options.Value, http, ct);
            await audit.SecurityAsync(AuditActions.TokenIssued, user.Id, user.UserName, "API sign-in", ct: ct);
            return Results.Ok(tokens);
        });

        auth.MapPost("/refresh", async (ApiRefreshRequest? request, UserManager<AppUser> users, ApiAccessTokenIssuer issuer,
            ApiRefreshTokenStore refreshTokens, IOptions<ApiAuthOptions> options, HttpContext http, ILoggerFactory logs, AuditTrail audit, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request?.RefreshToken)) return EndpointResults.Invalid("refreshToken", "A refresh token is required.");
            var result = await refreshTokens.RotateAsync(request.RefreshToken, TimeSpan.FromDays(options.Value.RefreshTokenDays), ClientIp(http), ct);
            if (result.Failure == ApiRefreshTokenStore.RefreshFailure.Reused)
            {
                logs.CreateLogger("CourierTracking.Api.Authentication").LogWarning("A refresh token was used again after being replaced; its token family was revoked.");
                await audit.SecurityAsync(AuditActions.TokenRefreshRejected, result.User?.Id, result.User?.UserName,
                    "A replaced refresh token was presented again (possible theft); all tokens from that sign-in were revoked", ct: ct);
            }
            if (result.User is null || result.Token is null) return Unauthorized();
            await audit.SecurityAsync(AuditActions.TokenRefreshed, result.User.Id, result.User.UserName, "API access token renewed", ct: ct);
            var roles = await users.GetRolesAsync(result.User);
            var (access, accessExpires) = issuer.Create(result.User.Id, result.User.UserName ?? result.User.Id, roles, result.User.SecurityStamp ?? "");
            return Results.Ok(new ApiTokenResponse(access, accessExpires, result.Token.Token, result.Token.ExpiresUtc));
        });

        auth.MapPost("/logout", async (ApiRefreshRequest? request, ApiRefreshTokenStore refreshTokens, AuditTrail audit, CancellationToken ct) =>
        {
            if (!string.IsNullOrWhiteSpace(request?.RefreshToken) && await refreshTokens.RevokeAsync(request.RefreshToken, ct) is { } owner)
                await audit.SecurityAsync(AuditActions.TokenRevoked, owner.Id, owner.UserName, "API sign-out", ct: ct);
            return Results.NoContent();
        });

        return app;
    }

    private static async Task<ApiTokenResponse> IssueAsync(AppUser user, UserManager<AppUser> users, ApiAccessTokenIssuer issuer,
        ApiRefreshTokenStore refreshTokens, ApiAuthOptions options, HttpContext http, CancellationToken ct)
    {
        var stamp = await users.GetSecurityStampAsync(user);
        var (access, accessExpires) = issuer.Create(user.Id, user.UserName ?? user.Id, await users.GetRolesAsync(user), stamp);
        var refresh = await refreshTokens.IssueAsync(user, stamp, TimeSpan.FromDays(options.RefreshTokenDays), ClientIp(http), ct);
        return new ApiTokenResponse(access, accessExpires, refresh.Token, refresh.ExpiresUtc);
    }

    private static string? ClientIp(HttpContext http) => http.Connection.RemoteIpAddress?.ToString();

    /// <summary>401 with "mfaRequired": true. Send the request again with Code.</summary>
    private static IResult MfaRequired() => TypedResults.Problem(
        "Enter the 6-digit code from your authenticator app (or a recovery code) in Code.",
        statusCode: StatusCodes.Status401Unauthorized, title: "Verification code required",
        extensions: new Dictionary<string, object?> { ["mfaRequired"] = true });

    private static IResult Unauthorized() => TypedResults.Problem(
        "The email or password is incorrect, the account is locked, or the session has ended. Sign in again.",
        statusCode: StatusCodes.Status401Unauthorized, title: "Sign-in failed");
}
