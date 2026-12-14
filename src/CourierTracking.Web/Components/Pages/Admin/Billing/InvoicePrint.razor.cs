using System.Globalization;
using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Billing;

public partial class InvoicePrint
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    private InvoiceDetailsDto? inv;
    private ApiProblem? problem;

    protected override async Task OnParametersSetAsync()
    {
        if (inv?.Id == Id) return;
        try { inv = await Api.GetInvoiceAsync(Id); }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private static string Amount(decimal value) => value == 0 ? "—" : value.ToString("#,##0.00", CultureInfo.GetCultureInfo("en-IN"));

    private async Task Print() => await JS.InvokeVoidAsync("ctPortal.print");
}
