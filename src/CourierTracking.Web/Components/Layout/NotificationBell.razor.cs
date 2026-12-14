using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Layout;

public partial class NotificationBell : IAsyncDisposable
{
    private static readonly TimeSpan RefreshEvery = TimeSpan.FromMinutes(1);

    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private ILogger<NotificationBell> Logger { get; set; } = default!;

    /// <summary>The user's main role, which decides where some alerts link to.</summary>
    [Parameter, EditorRequired] public string Role { get; set; } = "";

    private ElementReference container, trigger;
    private Dismisser? dismisser;
    private AlertsDto? alerts;
    private bool open, loading, failed;
    private string announcement = "";
    private readonly CancellationTokenSource stop = new();
    private int lastBadge = -1;

    private int Badge => alerts?.Items.Count ?? 0;
    /// <summary>The badge takes the colour of the most serious alert.</summary>
    private string BadgeClass => alerts?.Items.Any(a => a.Severity == "critical") == true ? "is-critical"
        : alerts?.Items.Any(a => a.Severity == "warning") == true ? "" : "is-info";
    private string ButtonLabel => alerts is null ? "Alerts" : alerts.Items.Count == 0 ? "Alerts, nothing needs attention"
        : $"Alerts, {alerts.Items.Count} {(alerts.Items.Count == 1 ? "item" : "items")}";

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        dismisser = new Dismisser(JS, escape => InvokeAsync(async () =>
        {
            await Close();
            if (escape) await trigger.FocusAsync();
        }));
        await LoadAsync();
        _ = PollAsync(stop.Token);
    }

    private async Task PollAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(RefreshEvery);
        try
        {
            while (await timer.WaitForNextTickAsync(ct)) await InvokeAsync(LoadAsync);
        }
        catch (OperationCanceledException) { }
    }

    private async Task LoadAsync()
    {
        if (loading) return;
        loading = true;
        try
        {
            alerts = await Api.GetMyAlertsAsync(stop.Token);
            failed = false;
            // Tell screen-reader users when the number of things needing attention changes, not on every refresh.
            if (lastBadge >= 0 && Badge != lastBadge) announcement = Badge == 0 ? "No alerts need attention." : $"{Badge} {(Badge == 1 ? "alert needs" : "alerts need")} attention.";
            lastBadge = Badge;
        }
        catch (OperationCanceledException) { return; }
        catch (Exception ex)
        {
            failed = true;
            Logger.LogWarning(ex, "Loading alerts failed");
        }
        finally { loading = false; }
        StateHasChanged();
    }

    private Task RefreshAsync() => LoadAsync();

    private async Task Toggle()
    {
        if (open) { await Close(); return; }
        open = true;
        StateHasChanged();
        if (dismisser is not null) await dismisser.OpenAsync(container);
        await LoadAsync();
    }

    private async Task Close()
    {
        if (!open) return;
        open = false;
        if (dismisser is not null) await dismisser.CloseAsync();
        StateHasChanged();
    }

    private static string SeverityLabel(string severity) => severity switch { "critical" => "urgent", "warning" => "needs attention", _ => "for information" };

    private string Waiting(DateTime? oldestUtc)
    {
        if (oldestUtc is not DateTime oldest || alerts is null) return "";
        var age = alerts.GeneratedUtc - oldest;
        return age.TotalHours < 1 ? "oldest under an hour"
            : age.TotalDays < 1 ? $"oldest {(int)age.TotalHours} h"
            : $"oldest {(int)age.TotalDays} {((int)age.TotalDays == 1 ? "day" : "days")}";
    }

    private (string Title, string Detail, string Href, string Icon) Describe(AlertDto a)
    {
        var waiting = Waiting(a.OldestUtc);
        string With(string text) => waiting.Length == 0 ? text : $"{text} · {waiting}";
        var agent = Role == "DeliveryAgent";
        return a.Key switch
        {
            AlertKeys.Exceptions => ("Exceptions on hold", With("Address issues, holds, damage or loss to resolve"), "/admin/deliveries?tab=exceptions", "alert"),
            AlertKeys.FailedNotifications => ("Customer messages failed", With("Email or SMS could not be sent in the last 7 days"), "/admin/notifications", "mail"),
            AlertKeys.Delayed => ("Past expected delivery", agent || Role == "Staff" ? "Your shipments past their promised date" : "Shipments past their promised date", "/admin/shipments?delayed=true", "hourglass"),
            AlertKeys.FailedDeliveries => ("Failed delivery attempts", agent ? "Your shipments waiting for another attempt" : "Waiting to be rescheduled or returned", "/admin/deliveries?tab=failed", "truck"),
            AlertKeys.FailedPickups => ("Failed pickups", "Collections that need a new slot", "/admin/pickups", "pickup"),
            AlertKeys.CodNotDeposited => ("Cash not handed in", With("Collected over 24 hours ago, not yet deposited"), "/admin/cod", "wallet"),
            AlertKeys.OverdueInvoices => ("Overdue invoices", "Past their due date with money still owed", "/admin/invoices?status=overdue", "receipt"),
            AlertKeys.UnscheduledPickups => ("Pickups to schedule", With("Booked, with no pickup slot yet"), "/admin/pickups", "calendar"),
            AlertKeys.InboundManifests => ("Inbound manifests", "Dispatched to your branch, not yet received", "/admin/manifests", "warehouse"),
            AlertKeys.MyPickups => ("Your pickups", "Scheduled collections assigned to you", "/admin/pickups", "pickup"),
            AlertKeys.MyDeliveries => ("Ready for you to deliver", "Assigned to you and waiting at your branch", "/admin/deliveries", "package"),
            _ => (a.Key, "", "/admin/shipments", "info"),
        };
    }

    public async ValueTask DisposeAsync()
    {
        await stop.CancelAsync();
        stop.Dispose();
        if (dismisser is not null) await dismisser.DisposeAsync();
    }
}
