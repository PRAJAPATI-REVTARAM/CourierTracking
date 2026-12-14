using CourierTracking.Contracts.Api;
using CourierTracking.Web.Components.Shared;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Reports;

public partial class ReportView : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 50;
    private const string QBranch = "branch", QVoid = "void", QGroup = "group", QSearch = "q";

    private static readonly (string Format, string Label)[] Formats =
        [(ReportExportFormats.Csv, "CSV"), (ReportExportFormats.Excel, "Excel"), (ReportExportFormats.Pdf, "PDF")];

    /// <summary>The list filters: report filter name, address parameter, accessible label, and the "no filter" option.</summary>
    private static readonly (string Filter, string Param, string Label, string All)[] ChoiceFilters =
    [
        (ReportFilters.Status, "status", "Status", "All statuses"),
        (ReportFilters.ServiceType, "service", "Service", "All services"),
        (ReportFilters.PaymentMode, "payment", "Payment mode", "All payment modes"),
        (ReportFilters.CodStatus, "cod", "COD status", "All COD statuses"),
        (ReportFilters.ReturnReason, "reason", "Return reason", "All reasons"),
        (ReportFilters.Role, "role", "Role", "All field staff"),
    ];

    private List<ReportDefinitionDto>? definitions;
    private ReportDefinitionDto? definition;
    private ReportResultDto? result;
    private List<BranchDto> branches = [];
    private ApiProblem? problem;
    private bool isAdmin, loading = true;
    private string? exporting;
    private string? loadedKey;
    private string searchText = "";
    private CancellationTokenSource? searchDelay;

    private string Title => definition?.Title ?? result?.Title ?? "Report";
    private bool CanExport => result is not null && !loading;
    private string PrintHref => $"/admin/reports/{KindSegment(definition?.Kind ?? Kind)}/print{FilterQueryString}";
    private string SearchHint => definition?.Kind switch
    {
        ReportKinds.CustomerShipments => "Account, sender name, company or mobile",
        ReportKinds.Outstanding => "Customer, account code or invoice number",
        ReportKinds.AuditActivity => "Person",
        ReportKinds.Tax => "Invoice number, customer or GSTIN",
        ReportKinds.CodCollections => "Tracking number or agent",
        _ => "Tracking number, name or city",
    };

    /// <summary>A totals cell: the first holds the row's caption ("Total" when the report gives none), empty cells stay empty.</summary>
    private static string TotalCell(List<string?> totals, int i, string type) =>
        i == 0 && string.IsNullOrEmpty(totals[0]) && totals.Skip(1).All(t => t is not "Total") ? "Total"
        : string.IsNullOrEmpty(totals[i]) ? "" : ReportFormat.IsNumeric(type) ? ReportFormat.Cell(totals[i], type) : totals[i]!;

    private bool Has(string filter) => definition?.Filters.Contains(filter) == true;

    protected override async Task OnInitializedAsync()
    {
        isAdmin = PortalClaims.PrimaryRole((await AuthState.GetAuthenticationStateAsync()).User) == "Admin";
        if (isAdmin)
        {
            try { branches = await Api.GetBranchesAsync(); } catch (Exception) { branches = []; }
        }
    }

    /// <summary>Every filter lives in the address, so a filter change navigates and this reloads the report.</summary>
    protected override async Task OnParametersSetAsync()
    {
        var key = FilterKey;
        if (key == loadedKey) return;
        loadedKey = key;
        searchText = SearchQuery ?? "";
        loading = true;
        try
        {
            definitions ??= await Api.GetReportsAsync();
            definition = definitions.FirstOrDefault(d => string.Equals(d.Kind, Kind, StringComparison.OrdinalIgnoreCase));
            var page = await Api.GetReportAsync(Kind, BuildQuery(PageQuery, PageSize));
            if (key != loadedKey) return; // a newer filter change has started loading
            result = page;
            definition ??= definitions.FirstOrDefault(d => d.Kind == page.Kind);
            problem = null;
        }
        catch (Exception ex)
        {
            if (key != loadedKey) return;
            result = null;
            problem = ApiProblem.From(ex);
        }
        finally
        {
            if (key == loadedKey) loading = false;
        }
    }

    private string? Current(string param) => param switch
    {
        "status" => StatusQuery,
        "service" => ServiceQuery,
        "payment" => PaymentQuery,
        "cod" => CodQuery,
        "reason" => ReasonQuery,
        "role" => RoleQuery,
        _ => null,
    };

    private Task SetAsync(string param, object? value) => NavigateAsync(new Dictionary<string, object?> { [param] = Normalise(value) });

    private Task RangeChanged(DateRange range) => NavigateAsync(new Dictionary<string, object?>
    {
        ["from"] = range.From?.ToString("yyyy-MM-dd"),
        ["to"] = range.To?.ToString("yyyy-MM-dd"),
    });

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new CancellationTokenSource();
        var token = searchDelay.Token;
        try { await Task.Delay(350, token); } catch (TaskCanceledException) { return; }
        await SetAsync(QSearch, searchText);
    }

    private Task GoToPage(int page) => NavigateAsync(new Dictionary<string, object?> { ["page"] = page <= 1 ? null : page }, keepPage: true);

    /// <summary>Applies filter changes to the address. Any filter change returns to the first page.</summary>
    private Task NavigateAsync(Dictionary<string, object?> changes, bool keepPage = false)
    {
        if (!keepPage) changes["page"] = null;
        Nav.NavigateTo(Nav.GetUriWithQueryParameters(changes), replace: true);
        return Task.CompletedTask;
    }

    private static object? Normalise(object? value) => value switch
    {
        null => null,
        string s when string.IsNullOrWhiteSpace(s) => null,
        string s => s.Trim(),
        _ => value,
    };

    private async Task ExportAsync(string format)
    {
        if (exporting is not null || result is null) return;
        exporting = format;
        try
        {
            using var response = await Api.ExportReportAsync(definition?.Kind ?? Kind, BuildQuery(null, null), format);
            if (!response.IsSuccessStatusCode)
            {
                Toasts.Error(ApiProblem.FromResponse(response.StatusCode, await response.Content.ReadAsStringAsync()).Message);
                return;
            }
            var headers = response.Content.Headers;
            var fileName = headers.ContentDisposition?.FileNameStar ?? headers.ContentDisposition?.FileName?.Trim('"') ?? $"{Kind}.{format}";
            var contentType = headers.ContentType?.MediaType ?? "application/octet-stream";
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reference = new DotNetStreamReference(stream);
            await JS.InvokeVoidAsync("ctPortal.download", fileName, contentType, reference);
            Toasts.Success("Report downloaded. Exports are recorded in the audit log.");
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { exporting = null; }
    }

    public void Dispose() => searchDelay?.Cancel();
}
