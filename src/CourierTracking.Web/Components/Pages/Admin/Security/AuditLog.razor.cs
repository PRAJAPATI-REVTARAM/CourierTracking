using CourierTracking.Contracts.Api;
using CourierTracking.Web.Components.Shared;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Security;

public partial class AuditLog : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 50;
    private static readonly (string Code, string Label)[] Categories =
        [("", "All"), (AuditCategories.Security, "Sign-in & security"), (AuditCategories.Data, "Data changes")];

    private List<AuditLogDto> items = [];
    private AuditFiltersDto filters = new([], []);
    private ApiProblem? problem;
    private string category = "", action = "", entityType = "", search = "";
    private DateOnly? from, to;
    private int page = 1, total;
    private bool loading = true, exporting;
    private CancellationTokenSource? searchDelay;

    [SupplyParameterFromQuery(Name = "entityId")] public string? EntityIdQuery { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? SearchQuery { get; set; }

    private bool ActiveFilters => category != "" || action != "" || entityType != "" || search != "" || from is not null || to is not null || EntityIdQuery is not null;

    protected override async Task OnInitializedAsync()
    {
        search = SearchQuery ?? "";
        try { filters = await Api.GetAuditFiltersAsync(); }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            var result = await Api.GetAuditLogsAsync(Day(from), Day(to), Blank(category), Blank(action), Blank(entityType), EntityIdQuery, null, Blank(search), page, PageSize);
            items = result.Items;
            total = result.TotalCount;
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private static string Tone(AuditLogDto e) => e.Action switch
    {
        AuditActions.SignInFailed or AuditActions.MfaChallengeFailed or AuditActions.TokenRefreshRejected or AuditActions.AccessDenied => "warning",
        AuditActions.LockedOut or AuditActions.Deleted or AuditActions.MfaDisabled or AuditActions.MfaReset => "danger",
        AuditActions.SignIn or AuditActions.MfaEnabled or AuditActions.Created => "success",
        _ => "info",
    };

    private async Task SetCategory(string code)
    {
        category = code;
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
            using var response = await Api.ExportAuditLogsAsync(Day(from), Day(to), Blank(category), Blank(action), Blank(entityType), EntityIdQuery, null, Blank(search));
            if (!response.IsSuccessStatusCode)
            {
                Toasts.Error(ApiProblem.FromResponse(response.StatusCode, await response.Content.ReadAsStringAsync()).Message);
                return;
            }
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "audit-log.csv";
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reference = new DotNetStreamReference(stream);
            await JS.InvokeVoidAsync("ctPortal.download", fileName, "text/csv", reference);
            Toasts.Success("Export downloaded. The export itself is recorded in the audit log.");
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { exporting = false; }
    }

    private static string? Day(DateOnly? d) => d?.ToString("yyyy-MM-dd");
    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose() => searchDelay?.Cancel();
}
