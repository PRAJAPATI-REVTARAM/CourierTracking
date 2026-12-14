using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class ManifestPrint
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Options.IOptions<PublicSiteOptions> Site { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    private ManifestDetailsDto? m;
    private ApiProblem? problem;

    protected override async Task OnParametersSetAsync()
    {
        try { m = await Api.GetManifestAsync(Id); problem = null; }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private static string City(string city) => city.Split(',')[0];
    private async Task Print() => await JS.InvokeVoidAsync("ctPortal.print");
}
