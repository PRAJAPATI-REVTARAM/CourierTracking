using System.Globalization;
using System.Text;
using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Identity;

/// <summary>Two-step verification settings (section "Security").</summary>
public sealed class MfaOptions
{
    public const string SectionName = "Security";
    /// <summary>Roles that must use two-step verification, e.g. ["Admin"]. Empty: it is optional for everyone.</summary>
    public string[] RequireMfaForRoles { get; set; } = [];
    /// <summary>The name shown in the authenticator app.</summary>
    public string MfaIssuer { get; set; } = "CourierTracking";
}

/// <summary>Result of checking a second-factor code.</summary>
public enum MfaCheck { Valid, ValidRecoveryCode, Invalid, LockedOut }

/// <summary>
/// Authenticator-app (TOTP, RFC 6238) two-step verification on top of ASP.NET Core Identity: setup, enable, disable,
/// recovery codes and administrator reset. A wrong code counts as a failed sign-in, so the normal lockout (5 failures)
/// stops guessing. Enabling, disabling or resetting changes the account's security stamp, which ends its other sessions.
/// </summary>
public sealed class MfaService(UserManager<AppUser> users, IUserStore<AppUser> store, IOptions<MfaOptions> options)
{
    public const int RecoveryCodeCount = 10;
    private const string AuthenticatorUriFormat = "otpauth://totp/{0}:{1}?secret={2}&issuer={0}&digits=6";

    public async Task<bool> IsRequiredAsync(AppUser user)
    {
        var required = options.Value.RequireMfaForRoles;
        if (required.Length == 0) return false;
        var roles = await users.GetRolesAsync(user);
        return roles.Any(r => required.Contains(r, StringComparer.OrdinalIgnoreCase));
    }

    public async Task<MfaStatusDto> StatusAsync(AppUser user)
    {
        var enabled = await users.GetTwoFactorEnabledAsync(user);
        return new MfaStatusDto(enabled, enabled ? await users.CountRecoveryCodesAsync(user) : 0, await IsRequiredAsync(user),
            !enabled && !string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user)));
    }

    /// <summary>Creates a new secret for an account that does not use two-step verification yet. Returns null when it already does.</summary>
    public async Task<MfaSetupDto?> BeginSetupAsync(AppUser user)
    {
        if (await users.GetTwoFactorEnabledAsync(user)) return null;
        // Written through the store, not UserManager.ResetAuthenticatorKeyAsync: that also changes the security stamp,
        // which would sign the person out of the page they are setting it up on.
        var key = users.GenerateNewAuthenticatorKey();
        await ((IUserAuthenticatorKeyStore<AppUser>)store).SetAuthenticatorKeyAsync(user, key, CancellationToken.None);
        Check(await users.UpdateAsync(user));
        var label = Uri.EscapeDataString(user.Email ?? user.UserName ?? user.Id);
        var issuer = Uri.EscapeDataString(options.Value.MfaIssuer);
        return new MfaSetupDto(FormatKey(key), string.Format(CultureInfo.InvariantCulture, AuthenticatorUriFormat, issuer, label, key));
    }

    /// <summary>Turns two-step verification on after the first code from the app is confirmed. Returns the recovery codes, or null for a wrong code.</summary>
    public async Task<List<string>?> EnableAsync(AppUser user, string code)
    {
        if (await users.GetTwoFactorEnabledAsync(user) || string.IsNullOrEmpty(await users.GetAuthenticatorKeyAsync(user))) return null;
        if (!await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, Normalize(code)))
        {
            await users.AccessFailedAsync(user);
            return null;
        }
        await users.ResetAccessFailedCountAsync(user);
        var codes = (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))?.ToList() ?? [];
        Check(await users.SetTwoFactorEnabledAsync(user, true));
        return codes;
    }

    /// <summary>Checks a sign-in code: an authenticator code or a recovery code (which is then used up).</summary>
    public async Task<MfaCheck> CheckAsync(AppUser user, string? code)
    {
        if (await users.IsLockedOutAsync(user)) return MfaCheck.LockedOut;
        var normalized = Normalize(code);
        if (normalized.Length == 0) return MfaCheck.Invalid;
        var result = MfaCheck.Invalid;
        if (normalized.Length == 6 && normalized.All(char.IsAsciiDigit))
        {
            if (await users.VerifyTwoFactorTokenAsync(user, users.Options.Tokens.AuthenticatorTokenProvider, normalized)) result = MfaCheck.Valid;
        }
        else if ((await users.RedeemTwoFactorRecoveryCodeAsync(user, NormalizeRecoveryCode(code))).Succeeded)
            result = MfaCheck.ValidRecoveryCode;

        if (result == MfaCheck.Invalid)
        {
            await users.AccessFailedAsync(user);
            return await users.IsLockedOutAsync(user) ? MfaCheck.LockedOut : MfaCheck.Invalid;
        }
        await users.ResetAccessFailedCountAsync(user);
        return result;
    }

    /// <summary>The person turns it off (a current code is required). False for a wrong code.</summary>
    public async Task<bool> DisableAsync(AppUser user, string code)
    {
        if (!await users.GetTwoFactorEnabledAsync(user)) return true;
        if (await CheckAsync(user, code) is MfaCheck.Invalid or MfaCheck.LockedOut) return false;
        await ClearAsync(user);
        return true;
    }

    public async Task<List<string>?> RegenerateRecoveryCodesAsync(AppUser user, string code)
    {
        if (!await users.GetTwoFactorEnabledAsync(user)) return null;
        if (await CheckAsync(user, code) is not MfaCheck.Valid) return null; // an authenticator code, not a recovery code
        return (await users.GenerateNewTwoFactorRecoveryCodesAsync(user, RecoveryCodeCount))?.ToList() ?? [];
    }

    /// <summary>An administrator removes two-step verification from an account whose phone was lost. The person sets it up again.</summary>
    public Task AdminResetAsync(AppUser user) => ClearAsync(user);

    private async Task ClearAsync(AppUser user)
    {
        Check(await users.SetTwoFactorEnabledAsync(user, false));
        // ResetAuthenticatorKeyAsync replaces the secret and changes the security stamp: other sessions end.
        Check(await users.ResetAuthenticatorKeyAsync(user));
        Check(await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "AuthenticatorKey"));
        Check(await users.RemoveAuthenticationTokenAsync(user, "[AspNetUserStore]", "RecoveryCodes"));
    }

    /// <summary>An authenticator code as typed ("123 456", "123-456") reduced to its digits.</summary>
    public static string Normalize(string? code) => (code ?? "").Replace(" ", "", StringComparison.Ordinal).Replace("-", "", StringComparison.Ordinal).Trim();

    /// <summary>Recovery codes are issued as "XXXXX-XXXXX"; accept them typed in lower case, with spaces or without the hyphen.</summary>
    public static string NormalizeRecoveryCode(string? code)
    {
        var compact = Normalize(code).ToUpperInvariant();
        return compact.Length == 10 ? $"{compact[..5]}-{compact[5..]}" : compact;
    }

    private static string FormatKey(string key)
    {
        var text = new StringBuilder();
        for (var i = 0; i < key.Length; i += 4) text.Append(key.AsSpan(i, Math.Min(4, key.Length - i))).Append(' ');
        return text.ToString().TrimEnd().ToLowerInvariant();
    }

    private static void Check(IdentityResult result)
    {
        if (!result.Succeeded) throw new InvalidOperationException(string.Join("; ", result.Errors.Select(e => e.Description)));
    }
}
