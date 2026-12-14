namespace CourierTracking.Contracts.Api;

/// <summary>POST /api/v1/auth/login — for API clients (scripts, integrations, mobile apps). The Blazor portal signs in with its own cookie.</summary>
/// <param name="Code">Required when the account uses two-step verification: the 6-digit authenticator code or a recovery code.</param>
public sealed record ApiLoginRequest(string Email, string Password, string? Code = null);

/// <summary>POST /api/v1/auth/refresh and /api/v1/auth/logout.</summary>
public sealed record ApiRefreshRequest(string RefreshToken);

/// <summary>Send <see cref="AccessToken"/> as "Authorization: Bearer …". Exchange <see cref="RefreshToken"/> for a new pair before the access token expires; each refresh token works once.</summary>
public sealed record ApiTokenResponse(string AccessToken, DateTime AccessTokenExpiresUtc, string RefreshToken, DateTime RefreshTokenExpiresUtc, string TokenType = "Bearer");

/// <summary>Two-step verification (authenticator app) for the signed-in account.</summary>
/// <param name="Required">An administrator requires it for this account's role (Security:RequireMfaForRoles).</param>
public sealed record MfaStatusDto(bool Enabled, int RecoveryCodesLeft, bool Required, bool SetupPending);

/// <summary>Scan <see cref="AuthenticatorUri"/> as a QR code, or type <see cref="SharedKey"/> into the authenticator app.</summary>
public sealed record MfaSetupDto(string SharedKey, string AuthenticatorUri);

/// <summary>A 6-digit authenticator code, or (where accepted) a recovery code.</summary>
public sealed record MfaCodeRequest(string Code);

/// <summary>One-time recovery codes. Shown once: only the account can see them, and only now.</summary>
public sealed record MfaRecoveryCodesDto(List<string> Codes);
