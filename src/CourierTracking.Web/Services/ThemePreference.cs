using CourierTracking.Contracts.Api;

namespace CourierTracking.Web.Services;

/// <summary>
/// The colour scheme choice (light, dark or system) is kept in a first-party cookie so the server renders the right theme
/// on the very first response. Signed-in staff also have it saved on their account, and signing in copies it into the
/// cookie, so it follows them between browsers. It is a display preference only and is not used for anything else.
/// </summary>
public static class ThemePreference
{
    public const string CookieName = "ct_theme";
    /// <summary>Client hint some browsers send once the server has asked for it (Accept-CH), so "system" renders right first time.</summary>
    public const string SchemeHint = "Sec-CH-Prefers-Color-Scheme";

    /// <summary>The stored choice; visitors who never chose get light.</summary>
    public static string Normalize(string? value) => ThemePreferences.IsValid(value) ? value! : ThemePreferences.Light;

    /// <summary>The scheme to render: light or dark. "system" uses the browser's hint when it sent one (corrected in the page otherwise).</summary>
    public static string Resolve(string preference, string? schemeHint) => preference switch
    {
        ThemePreferences.Dark => ThemePreferences.Dark,
        ThemePreferences.System => schemeHint?.Trim().Trim('"') == "dark" ? ThemePreferences.Dark : ThemePreferences.Light,
        _ => ThemePreferences.Light,
    };

    public static CookieOptions CookieOptions(bool secure) => new()
    {
        Path = "/", MaxAge = TimeSpan.FromDays(365), SameSite = SameSiteMode.Lax, Secure = secure, HttpOnly = false, IsEssential = true,
    };
}
