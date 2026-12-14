using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Admin.Notifications;

public partial class NotificationOutbox : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 25;
    private static readonly (string Code, string Label)[] Statuses =
        [("", "All"), ("Pending", "Pending"), ("Failed", "Failed"), ("Sent", "Sent"), ("Skipped", "Skipped"), ("Cancelled", "Cancelled")];

    private NotificationMessagesDto? data;
    private List<NotificationMessageDto> items = [];
    private List<NotificationAttemptDto> attempts = [];
    private NotificationMessageDto? viewing;
    private ApiProblem? problem;
    private string status = "", channel = "", search = "";
    private int page = 1, total;
    private bool loading = true, busy, viewOpen;
    private CancellationTokenSource? searchDelay;

    [SupplyParameterFromQuery(Name = "q")] public string? Query { get; set; }

    protected override Task OnInitializedAsync()
    {
        search = Query?.Trim() ?? "";
        return LoadAsync();
    }

    private int? Count(string code) => data?.Counts is not { } c ? null : code switch
    {
        "Pending" => c.Pending, "Failed" => c.Failed, "Sent" => c.Sent, "Skipped" => c.Skipped, "Cancelled" => c.Cancelled, _ => null,
    };

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            data = await Api.GetNotificationMessagesAsync(status == "" ? null : status, channel == "" ? null : channel,
                string.IsNullOrWhiteSpace(search) ? null : search.Trim(), page, PageSize);
            items = data.Page.Items;
            total = data.Page.TotalCount;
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

    private async Task OpenAsync(NotificationMessageDto m)
    {
        viewing = m;
        attempts = [];
        viewOpen = true;
        try { attempts = await Api.GetNotificationAttemptsAsync(m.Id); }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
    }

    private async Task RetryAsync(NotificationMessageDto m) => await Act(() => Api.RetryNotificationAsync(m.Id), "Message queued to send again.");
    private async Task CancelAsync(NotificationMessageDto m) => await Act(() => Api.CancelNotificationAsync(m.Id), "Message cancelled.");

    private async Task RetryFailedAsync()
    {
        if (busy) return;
        busy = true;
        try
        {
            var result = await Api.RetryFailedNotificationsAsync();
            Toasts.Success($"{result.Updated} failed message(s) queued to send again.");
            await LoadAsync();
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { busy = false; }
    }

    private async Task Act(Func<Task> action, string done)
    {
        if (busy) return;
        busy = true;
        try
        {
            await action();
            Toasts.Success(done);
            await LoadAsync();
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { busy = false; }
    }

    private static string Clip(string text) => text.Length <= 70 ? text : text[..70] + "…";

    public void Dispose() => searchDelay?.Cancel();
}
