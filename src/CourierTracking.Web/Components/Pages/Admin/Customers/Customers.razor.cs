using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Customers;

public partial class Customers : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 25;
    private static readonly (string Code, string Label)[] Statuses =
        [("", "Open"), (CustomerStatuses.Active, "Active"), (CustomerStatuses.OnHold, "On hold"), (CustomerStatuses.Closed, "Closed"), ("all", "All")];

    private List<CustomerListItemDto> items = [];
    private List<BranchDto> branches = [];
    private ApiProblem? problem;
    private string status = "", search = "", type = "", branchId = "";
    private int page = 1, total;
    private bool loading = true, isAdmin;
    private CancellationTokenSource? searchDelay;

    [SupplyParameterFromQuery(Name = "status")] public string? StatusQuery { get; set; }

    private bool ActiveFilters => status != "" || search != "" || type != "" || branchId != "";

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
            var result = await Api.GetCustomersAsync(Blank(search), Blank(type), Blank(status), Guid.TryParse(branchId, out var b) ? b : null, page, PageSize);
            items = result.Items;
            total = result.TotalCount;
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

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

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    public void Dispose() => searchDelay?.Cancel();
}
