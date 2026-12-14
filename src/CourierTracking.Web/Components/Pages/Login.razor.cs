using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages;

public partial class Login
{
    [SupplyParameterFromQuery(Name = "invalid")] public string? InvalidQuery { get; set; }
    [SupplyParameterFromQuery(Name = "expired")] public string? ExpiredQuery { get; set; }
    [SupplyParameterFromQuery(Name = "limited")] public string? LimitedQuery { get; set; }

    [Inject] private NavigationManager Nav { get; set; } = default!;

    private bool IsMfaStep => Nav.ToBaseRelativePath(Nav.Uri).Split('?')[0].Equals("login/mfa", StringComparison.OrdinalIgnoreCase);

    private string? Message =>
        LimitedQuery == "1" ? "Too many sign-in attempts from this device. Please wait a few minutes and try again."
        : ExpiredQuery == "1" && IsMfaStep ? "The page expired. Please enter the code again."
        : ExpiredQuery == "1" ? "The sign-in form expired. Please enter your details again."
        : InvalidQuery == "1" && IsMfaStep ? "That code is not right. Check the time on your phone and try the current code."
        : InvalidQuery == "1" ? "Email or password is incorrect, or the account is temporarily locked. Please try again."
        : null;
}
