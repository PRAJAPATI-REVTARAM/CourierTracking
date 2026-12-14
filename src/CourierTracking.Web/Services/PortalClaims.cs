using System.Security.Claims;

namespace CourierTracking.Web.Services;

public static class PortalClaims
{
    /// <summary>Staff display name, added to the sign-in cookie so the workspace header needs no database call.</summary>
    public const string DisplayName = "ct_display_name";

    /// <summary>Present when the account's role requires two-step verification and it is not set up yet.</summary>
    public const string MfaSetupRequired = "ct_mfa_setup_required";

    public static string Name(ClaimsPrincipal user) =>
        user.FindFirst(DisplayName)?.Value ?? user.Identity?.Name ?? "Signed in";

    public static string UserId(ClaimsPrincipal user) =>
        user.FindFirst(ClaimTypes.NameIdentifier)?.Value ?? user.FindFirst("sub")?.Value ?? "";

    public static string PrimaryRole(ClaimsPrincipal user) =>
        user.IsInRole("Admin") ? "Admin" : user.IsInRole("BranchManager") ? "BranchManager" : user.IsInRole("DeliveryAgent") ? "DeliveryAgent" : "Staff";

    public static string Initials(string name)
    {
        var parts = name.Split([' ', '.', '@'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Length switch
        {
            0 => "?",
            1 => parts[0][..1].ToUpperInvariant(),
            _ => (parts[0][..1] + parts[1][..1]).ToUpperInvariant(),
        };
    }
}
