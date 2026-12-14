using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components;

public partial class Routes
{
    /// <summary>Visitor IP captured by App.razor; forwarded to the API so rate limits apply per visitor.</summary>
    [Parameter] public string? ClientAddress { get; set; }
    /// <summary>Theme from the preference cookie, so the first render already uses it.</summary>
    [Parameter] public string Theme { get; set; } = "light";
    /// <summary>The choice behind <see cref="Theme"/>: light, dark or system.</summary>
    [Parameter] public string ThemeChoice { get; set; } = "light";
}
