using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components;

public partial class App
{
    [CascadingParameter] private HttpContext? HttpContext { get; set; }
    private string theme = "light";
    private string themeChoice = "light";

    protected override void OnInitialized()
    {
        themeChoice = ThemePreference.Normalize(HttpContext?.Request.Cookies[ThemePreference.CookieName]);
        theme = ThemePreference.Resolve(themeChoice, HttpContext?.Request.Headers[ThemePreference.SchemeHint]);
    }
}
