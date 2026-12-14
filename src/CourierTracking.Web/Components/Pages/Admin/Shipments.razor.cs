using CourierTracking.Contracts.Api;
using CourierTracking.Web.Components.Shared;
using CourierTracking.Domain;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Shipments : IAsyncDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private sealed record Column(string Key, string Title, string? Sort, bool Optional = true, string Css = "");
    private static readonly Column[] Columns =
    [
        new("tracking", "Tracking number", ShipmentSortFields.TrackingNumber, Optional: false, Css: "sticky-col"),
        new("booked", "Booked", ShipmentSortFields.BookedUtc),
        new("sender", "Sender", ShipmentSortFields.Sender),
        new("receiver", "Receiver", ShipmentSortFields.Receiver),
        new("origin", "Origin", ShipmentSortFields.Origin),
        new("destination", "Destination", ShipmentSortFields.Destination),
        new("service", "Service", ShipmentSortFields.ServiceType),
        new("status", "Status", ShipmentSortFields.Status, Optional: false),
        new("expected", "Expected", ShipmentSortFields.ExpectedDelivery),
        new("staff", "Assigned staff", null),
    ];

    [SupplyParameterFromQuery(Name = "search")] public string? SearchQuery { get; set; }
    [SupplyParameterFromQuery(Name = "status")] public string? StatusQuery { get; set; }
    [SupplyParameterFromQuery(Name = "delayed")] public bool? DelayedQuery { get; set; }
    [SupplyParameterFromQuery(Name = "branchId")] public Guid? BranchQuery { get; set; }

    private List<ShipmentListItemDto> items = [];
    private List<BranchDto> branches = [];
    private readonly HashSet<Guid> selected = [];
    private readonly HashSet<string> hidden = ["sender"];
    private ApiProblem? problem;
    private bool loading, exporting, columnsOpen, isAdmin, canCreate;
    private string search = "", status = "", service = "", branchId = "", role = "";
    private DateOnly? from, to;
    private bool delayed;
    private string sort = ShipmentSortFields.BookedUtc;
    private bool descending = true;
    private int page = 1, pageSize = 20, total;
    private CancellationTokenSource? searchDelay;
    private string? appliedKey;
    private static string QueryKey(string? search, string? status, bool delayed, Guid? branch) =>
        $"{search?.Trim()}|{status?.ToLowerInvariant()}|{delayed}|{branch}";

    private string Heading => delayed ? "Overdue shipments" : status switch
    {
        "Booked" => "Pickup queue",
        "OutForDelivery" => "Out for delivery",
        "" => role is "Staff" or "DeliveryAgent" ? "My shipments" : "Shipments",
        _ => $"{PortalText.Status(status)} shipments",
    };
    private string SubHeading => role switch
    {
        "Staff" => "Shipments where you are the assigned pickup staff.",
        "DeliveryAgent" => "Shipments assigned to you for delivery.",
        "BranchManager" => "Shipments in your branch, plus unassigned bookings you can claim.",
        _ => "Every shipment across all branches.",
    };
    private bool showMoreFilters;
    private int ActiveFilterCount => new[] { search.Trim().Length > 0, status != "", service != "", branchId != "", from is not null, to is not null, delayed }.Count(x => x);
    private bool AllOnPageSelected => items.Count > 0 && items.All(i => selected.Contains(i.Id));
    private bool Visible(Column c) => !hidden.Contains(c.Key);
    private bool Visible(string key) => !hidden.Contains(key);
    private int VisibleCount => Columns.Count(Visible);

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        role = PortalClaims.PrimaryRole(user);
        isAdmin = role == "Admin";
        canCreate = role != "DeliveryAgent";
        if (isAdmin)
        {
            try { branches = await Api.GetBranchesAsync(); } catch (Exception) { branches = []; }
        }
    }

    /// <summary>Sidebar links and the global search change only the query string; re-read it whenever it differs.</summary>
    protected override async Task OnParametersSetAsync()
    {
        var key = QueryKey(SearchQuery, StatusQuery, DelayedQuery == true, BranchQuery);
        if (key == appliedKey) return;
        appliedKey = key;
        search = SearchQuery ?? "";
        status = Enum.TryParse<ShipmentStatus>(StatusQuery, true, out var st) ? st.ToString() : "";
        delayed = DelayedQuery == true;
        branchId = BranchQuery?.ToString() ?? "";
        service = ""; from = to = null; page = 1;
        selected.Clear();
        await LoadAsync();
    }

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new CancellationTokenSource();
        var token = searchDelay.Token;
        try { await Task.Delay(300, token); } catch (TaskCanceledException) { return; }
        await FiltersChanged();
    }

    private ElementReference columnsMenu, columnsButton;
    private Dismisser? columnsDismisser;

    private async Task ToggleColumnsMenu()
    {
        if (columnsOpen) { await CloseColumnsMenu(false); return; }
        columnsOpen = true;
        columnsDismisser ??= new Dismisser(JS, escape => InvokeAsync(() => CloseColumnsMenu(escape)));
        StateHasChanged();
        await columnsDismisser.OpenAsync(columnsMenu);
    }

    private async Task CloseColumnsMenu(bool returnFocus)
    {
        if (!columnsOpen) return;
        columnsOpen = false;
        if (columnsDismisser is not null) await columnsDismisser.CloseAsync();
        StateHasChanged();
        if (returnFocus) await columnsButton.FocusAsync();
    }

    public async ValueTask DisposeAsync()
    {
        searchDelay?.Cancel();
        if (columnsDismisser is not null) await columnsDismisser.DisposeAsync();
    }

    private async Task RangeChanged(DateRange range)
    {
        (from, to) = (range.From, range.To);
        await FiltersChanged();
    }

    private async Task FiltersChanged()
    {
        page = 1;
        selected.Clear();
        SyncUrl();
        await LoadAsync();
    }

    private async Task ResetAsync()
    {
        search = status = service = branchId = "";
        from = to = null;
        delayed = false;
        await FiltersChanged();
    }

    /// <summary>Keeps the address bar in step with the main filters so the view can be bookmarked or shared internally.</summary>
    private void SyncUrl()
    {
        Guid? branch = Guid.TryParse(branchId, out var b) ? b : null;
        var url = Nav.GetUriWithQueryParameters("/admin/shipments", new Dictionary<string, object?>
        {
            ["search"] = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
            ["status"] = status == "" ? null : status,
            ["delayed"] = delayed ? true : null,
            ["branchId"] = branch,
        });
        appliedKey = QueryKey(string.IsNullOrWhiteSpace(search) ? null : search, status == "" ? null : status, delayed, branch);
        Nav.NavigateTo(url, new NavigationOptions { ReplaceHistoryEntry = true });
    }

    private ShipmentListQuery Query() => new()
    {
        Search = string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
        Status = status == "" ? null : status,
        ServiceType = service == "" ? null : service,
        BranchId = Guid.TryParse(branchId, out var b) ? b : null,
        From = from?.ToString("yyyy-MM-dd"),
        To = to?.ToString("yyyy-MM-dd"),
        Delayed = delayed ? true : null,
        Sort = sort,
        Descending = descending,
        Page = page,
        PageSize = pageSize,
    };

    private async Task LoadAsync()
    {
        loading = true;
        problem = null;
        try
        {
            var result = await Api.GetShipmentsAsync(Query());
            items = result.Items;
            total = result.TotalCount;
        }
        catch (Exception ex)
        {
            problem = ApiProblem.From(ex);
            items = [];
            total = 0;
        }
        finally { loading = false; }
    }

    private async Task GoToPage(int p) { page = p; await LoadAsync(); }

    private async Task SortBy(string field)
    {
        if (sort == field) descending = !descending;
        else { sort = field; descending = field is ShipmentSortFields.BookedUtc or ShipmentSortFields.ExpectedDelivery; }
        page = 1;
        await LoadAsync();
    }

    private string? AriaSort(string? field) => field is null || field != sort ? null : descending ? "descending" : "ascending";
    private string SortIcon(string field) => field != sort ? "sort" : descending ? "arrow-down" : "arrow-up";

    private void Select(Guid id, bool on) { if (on) selected.Add(id); else selected.Remove(id); }
    private void SelectPage(bool on) { foreach (var i in items) Select(i.Id, on); }
    private void ToggleColumn(string key, bool show) { if (show) hidden.Remove(key); else hidden.Add(key); }

    private async Task ExportAsync(bool selectedOnly)
    {
        if (exporting) return;
        exporting = true;
        try
        {
            using var response = await Api.ExportShipmentsAsync(Query() with { Page = 1 }, selectedOnly ? selected.ToArray() : null);
            if (!response.IsSuccessStatusCode)
            {
                Toasts.Error(ApiProblem.FromResponse(response.StatusCode, await response.Content.ReadAsStringAsync()).Message);
                return;
            }
            var fileName = response.Content.Headers.ContentDisposition?.FileNameStar ?? response.Content.Headers.ContentDisposition?.FileName?.Trim('"') ?? "shipments.csv";
            await using var stream = await response.Content.ReadAsStreamAsync();
            using var reference = new DotNetStreamReference(stream);
            await JS.InvokeVoidAsync("ctPortal.download", fileName, "text/csv", reference);
            Toasts.Success(selectedOnly ? $"Exported {selected.Count} selected shipment(s)." : "Export downloaded.");
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { exporting = false; }
    }

    private static string City(string value) => value.Split(',')[0];

}
