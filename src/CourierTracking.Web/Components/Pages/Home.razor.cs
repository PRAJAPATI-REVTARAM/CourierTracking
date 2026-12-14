using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages;

public partial class Home
{
    [Inject] private NavigationManager Navigation { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Options.IOptions<PublicSiteOptions> SiteOptions { get; set; } = default!;

    /// <summary>Backward compatibility with links of the form /?id=CRX2026000001.</summary>
    [SupplyParameterFromQuery(Name = "id")] public string? Id { get; set; }

    private PublicSiteOptions Site => SiteOptions.Value;

    protected override void OnParametersSet()
    {
        if (!string.IsNullOrWhiteSpace(Id))
            Navigation.NavigateTo($"/track?id={Uri.EscapeDataString(Id)}", replace: true);
    }

    private void Track(string normalized) => Navigation.NavigateTo($"/track/{Uri.EscapeDataString(normalized)}");
}
