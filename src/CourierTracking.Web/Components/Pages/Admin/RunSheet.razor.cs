using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class RunSheet
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Options.IOptions<PublicSiteOptions> Site { get; set; } = default!;

    [Parameter] public string AgentId { get; set; } = "";
    [SupplyParameterFromQuery(Name = "date")] public string? DateQuery { get; set; }
    private RunSheetDto? sheet;
    private ApiProblem? problem;
    private DateOnly? date;

    protected override async Task OnParametersSetAsync()
    {
        date = DateOnly.TryParseExact(DateQuery, "yyyy-MM-dd", out var d) ? d : DateOnly.FromDateTime(Time.ToLocal(DateTime.UtcNow));
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            sheet = await Api.GetRunSheetAsync(AgentId, date?.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); sheet = null; }
    }
    private async Task Print() => await JS.InvokeVoidAsync("ctPortal.print");
}
