using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class ShipmentLabel
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private Microsoft.Extensions.Options.IOptions<PublicSiteOptions> Site { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    [SupplyParameterFromQuery(Name = "format")] public string? Format { get; set; }
    private bool Awb => string.Equals(Format, "awb", StringComparison.OrdinalIgnoreCase);
    private ShipmentDetailsDto? s;
    private string? BranchCode;
    private ApiProblem? problem;

    protected override async Task OnParametersSetAsync()
    {
        if (s?.Id == Id) return;
        try
        {
            s = await Api.GetShipmentAsync(Id);
            if (s.BranchId is not null)
            {
                var page = await Api.GetShipmentsAsync(new ShipmentListQuery { Search = s.TrackingNumber, PageSize = 1 });
                BranchCode = page.Items.FirstOrDefault(x => x.Id == Id)?.BranchCode;
            }
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private async Task Print() => await JS.InvokeVoidAsync("ctPortal.print");
}
