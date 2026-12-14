using CourierTracking.Contracts.Api;
using CourierTracking.Web.Components.Shared;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Billing;

public partial class Invoices : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 25;
    private static readonly (string Code, string Label)[] Statuses =
        [("", "All"), ("open", "Unpaid"), ("overdue", "Overdue"), ("Paid", "Paid"), ("Void", "Void")];

    private List<InvoiceListItemDto> items = [];
    private List<BranchDto> branches = [];
    private ApiProblem? problem;
    private string status = "", search = "", branchId = "";
    private DateOnly? from, to;
    private int page = 1, total;
    private bool loading = true, exporting, isAdmin;
    private CancellationTokenSource? searchDelay;

    [SupplyParameterFromQuery(Name = "status")] public string? StatusQuery { get; set; }

    private bool ActiveFilters => status != "" || search != "" || branchId != "" || from is not null || to is not null;

    protected override async Task OnInitializedAsync()
    {
        if (Statuses.Any(x => x.Code == StatusQuery)) status = StatusQuery!;
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        if (isAdmin)
        {
            try { branches = (await Api.GetBranchesAsync()).Where(b => b.IsActive).ToList(); }
            catch (Exception ex) { problem = ApiProblem.From(ex); }
        }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            var result = await Api.GetInvoicesAsync(Blank(status), Blank(search), from?.ToString("yyyy-MM-dd"), to?.ToString("yyyy-MM-dd"), Branch, page, PageSize);
            items = result.Items;
            total = result.TotalCount;
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private Guid? Branch => Guid.TryParse(branchId, out var b) ? b : null;

    private async Task SetStatus(string code)
    {
        status = code;
        await FiltersChanged();
    }

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new CancellationTokenSource();
        var token = searchDelay.Token;
        try { await Task.Delay(300, token); } catch (TaskCanceledException) { return; }
        await FiltersChanged();
    }

    private async Task RangeChanged(DateRange range)
    {
        (from, to) = (range.From, range.To);
        await FiltersChanged();
    }

    private async Task FiltersChanged()
    {
        page = 1;
        await LoadAsync();
    }

    private async Task GoToPage(int value)
    {
        page = value;
        await LoadAsync();
    }

    private async Task ExportAsync()
    {
        if (exporting) return;
        exporting = true;
        try
        {
            using var response = await Api.ExportInvoicesAsync(Blank(status), Blank(search), from?.ToString("yyyy-MM-dd"), to?.ToString("yyyy-MM-dd"), Branch);
            if (!response.IsSuccessStatusCode)
            {
                Toasts.Error(ApiProblem.FromResponse(response.StatusCode, await response.Content.ReadAsStringAsync()).Message);
                return;
            }
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "invoices.csv";
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reference = new DotNetStreamReference(stream);
            await JS.InvokeVoidAsync("ctPortal.download", fileName, "text/csv", reference);
            Toasts.Success("Export downloaded.");
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { exporting = false; }
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose() => searchDelay?.Cancel();
}
