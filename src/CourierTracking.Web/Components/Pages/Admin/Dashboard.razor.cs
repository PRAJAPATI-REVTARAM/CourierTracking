using CourierTracking.Contracts.Api;
using CourierTracking.Web.Components.Portal.Charts;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Dashboard
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private static readonly (string Key, string Label)[] Presets =
        [("today", "Today"), ("yesterday", "Yesterday"), ("last7", "Last 7 days"), ("last30", "Last 30 days"), ("custom", "Custom")];
    private DashboardDto? data;
    private ApiProblem? problem;
    private bool loading, isAdmin;
    private string period = "last7";
    private DateOnly? customFrom, customTo;
    private string branchId = "";
    private List<BranchDto> branches = [];
    private string Today => DateOnly.FromDateTime(Time.ToLocal(DateTime.UtcNow)).ToString("yyyy-MM-dd");

    private IReadOnlyList<(string, int, string?)> StatusItems => data!.Statuses
        .Where(s => s.Count > 0 || s.Status is "Booked" or "InTransit" or "OutForDelivery" or "Delivered")
        .Select(s => (PortalText.Status(s.Status), s.Count, (string?)$"/admin/shipments?status={s.Status}")).ToList();

    protected override async Task OnInitializedAsync()
    {
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        if (isAdmin)
        {
            try { branches = (await Api.GetBranchesAsync()).Where(b => b.IsActive).ToList(); }
            catch (Exception) { branches = []; }
        }
        await LoadAsync();
    }

    private async Task SelectPeriod(string key)
    {
        period = key;
        if (key == "custom")
        {
            var today = DateOnly.FromDateTime(Time.ToLocal(DateTime.UtcNow));
            customTo ??= today;
            customFrom ??= today.AddDays(-13);
            return;
        }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        loading = true;
        problem = null;
        try
        {
            var from = period == "custom" ? customFrom?.ToString("yyyy-MM-dd") : null;
            var to = period == "custom" ? customTo?.ToString("yyyy-MM-dd") : null;
            Guid? branch = Guid.TryParse(branchId, out var b) ? b : null;
            var billingTask = LoadBillingAsync(from, to, branch);
            var trendsTask = LoadTrendsAsync(branch);
            data = await Api.GetDashboardAsync(period, from, to, branch);
            await Task.WhenAll(billingTask, trendsTask);
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private BillingKpisDto? billing;

    /// <summary>Billing figures are optional on the dashboard: a failure here must not hide the operational figures.</summary>
    private async Task LoadBillingAsync(string? from, string? to, Guid? branch)
    {
        try { billing = await Api.GetBillingKpisAsync(period, from, to, branch); }
        catch (Exception) { billing = null; }
    }

    private MonthlyTrendsDto? trends;
    private Guid? trendsBranch;
    private bool trendsLoaded;

    /// <summary>Twelve-month trends depend only on the branch, so a period change does not reload them. A failure leaves the section empty.</summary>
    private async Task LoadTrendsAsync(Guid? branch)
    {
        if (trendsLoaded && trendsBranch == branch && trends is not null) return;
        try { trends = await Api.GetDashboardTrendsAsync(12, branch); trendsBranch = branch; trendsLoaded = true; }
        catch (Exception) { trends = null; trendsLoaded = false; }
    }

    private static readonly IReadOnlyList<ChartSeries> VolumeSeries = [new("Booked", 1), new("Delivered", 2)];
    private static readonly IReadOnlyList<ChartSeries> RateSeries = [new("Delivery success", 1), new("On time (SLA)", 2)];
    private static readonly IReadOnlyList<ChartSeries> RevenueSeries = [new("Invoiced", 1), new("Collected", 2)];

    private static (string Short, string Full) MonthLabel(MonthlyTrendDto m)
    {
        var date = new DateTime(m.Year, m.Month, 1);
        return (date.ToString("MMM", System.Globalization.CultureInfo.InvariantCulture), date.ToString("MMMM yyyy", System.Globalization.CultureInfo.InvariantCulture));
    }

    private IReadOnlyList<ChartPoint> Monthly(Func<MonthlyTrendDto, double?[]> values) => trends!.Months.Select(m =>
    {
        var (shortLabel, full) = MonthLabel(m);
        return new ChartPoint(shortLabel, full, values(m));
    }).ToList();

    private IReadOnlyList<ChartPoint> MonthlyVolume => Monthly(m => [m.Booked, m.Delivered]);
    private IReadOnlyList<ChartPoint> MonthlyRates => Monthly(m => [m.DeliverySuccessRate, m.SlaCompliance]);
    private IReadOnlyList<ChartPoint> MonthlyRevenue => Monthly(m => [(double)m.Invoiced, (double)m.Collected]);

    /// <summary>"Jaipur, Rajasthan, India" → "Jaipur" for compact tables.</summary>
    private static string City(string value) => value.Split(',')[0];
}
