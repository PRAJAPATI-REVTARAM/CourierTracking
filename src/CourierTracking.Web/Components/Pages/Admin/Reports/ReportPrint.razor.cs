using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.Extensions.Options;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Reports;

/// <summary>A print-friendly copy of a report with the same filters. Long reports are cut at <see cref="MaxRows"/> rows.</summary>
public partial class ReportPrint
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private IOptions<PublicSiteOptions> Site { get; set; } = default!;

    /// <summary>The most rows the print view fetches (in pages of the API's largest page size); exports cover more.</summary>
    private const int MaxRows = 1_000;
    private const int FetchSize = 200;

    private ReportResultDto? result;
    private readonly List<List<string?>> rows = [];
    private ApiProblem? problem;
    private bool truncated;
    private string? loadedKey;

    private string BackHref => $"/admin/reports/{KindSegment(Kind)}{FilterQueryString}";

    protected override async Task OnParametersSetAsync()
    {
        if (FilterKey == loadedKey) return;
        loadedKey = FilterKey;
        rows.Clear();
        try
        {
            var page = 1;
            while (true)
            {
                var part = await Api.GetReportAsync(Kind, BuildQuery(page, FetchSize));
                result ??= part;
                rows.AddRange(part.Rows);
                if (rows.Count >= part.TotalRows || part.Rows.Count == 0 || rows.Count >= MaxRows) break;
                page++;
            }
            truncated = result!.TotalRows > rows.Count;
            if (rows.Count > MaxRows) rows.RemoveRange(MaxRows, rows.Count - MaxRows);
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private async Task Print() => await JS.InvokeVoidAsync("ctPortal.print");
}
