using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class ManifestDetails
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    private ManifestDetailsDto? m;
    private List<ManifestCandidateDto>? candidates;
    private ApiProblem? loadProblem, actionProblem;
    private string scan = "";
    private string? lastScan;
    private bool focusScan = true, lastScanOk, busy, dispatchOpen, cancelOpen, closeOpen, shortagesConfirmed;
    private Guid? highlight;

    private int Outstanding => m?.Items.Count(i => i.ItemStatus == "Loaded") ?? 0;

    protected override async Task OnParametersSetAsync() => await ReloadAsync();

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // Keep the cursor in the scan box after each scan, so a handheld scanner can be used continuously.
        if (focusScan && !busy && m is { } d && (d.CanLoad || d.CanReceive))
        {
            focusScan = false;
            await JS.InvokeVoidAsync("ctPortal.focus", "#scan");
        }
    }

    private async Task ReloadAsync()
    {
        try
        {
            m = await Api.GetManifestAsync(Id);
            loadProblem = null;
            if (m.CanLoad) await LoadCandidatesAsync(); else candidates = null;
        }
        catch (Exception ex) { loadProblem = ApiProblem.From(ex); m = null; }
    }

    private async Task LoadCandidatesAsync()
    {
        try { candidates = await Api.GetManifestCandidatesAsync(Id); }
        catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
    }

    private async Task ScanAsync()
    {
        var number = scan.Trim();
        if (number.Length == 0 || m is null) return;
        if (m.CanLoad) await LoadAsync(number);
        else await ReceiveAsync(number);
    }

    private Task LoadAsync(string number) => ScanCall(async () =>
    {
        var r = await Api.LoadManifestItemAsync(Id, new ManifestScanRequest(number));
        return (r.Item, $"{r.Item.TrackingNumber} loaded.");
    });

    private Task ReceiveAsync(string number) => ScanCall(async () =>
    {
        var r = await Api.ReceiveManifestItemAsync(Id, new ManifestScanRequest(number));
        if (r.ManifestClosed) Toasts.Success("Everything received. The manifest is closed.");
        return (r.Item, $"{r.Item.TrackingNumber} received.");
    });

    private async Task ScanCall(Func<Task<(ManifestItemDto Item, string Message)>> call)
    {
        if (busy) return;
        busy = true;
        actionProblem = null;
        try
        {
            var (item, message) = await call();
            lastScan = message;
            lastScanOk = true;
            highlight = item.ShipmentId;
            scan = "";
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            lastScan = ApiProblem.From(ex).Message;
            lastScanOk = false;
        }
        finally { busy = false; focusScan = true; }
    }

    private Task UnloadAsync(ManifestItemDto item) => Run(() => Api.UnloadManifestItemAsync(Id, item.ShipmentId), $"{item.TrackingNumber} removed.");
    private Task DispatchAsync() => Run(() => Api.DispatchManifestAsync(Id), "Manifest dispatched.", () => dispatchOpen = false);
    private Task CancelAsync() => Run(() => Api.CancelManifestAsync(Id), "Manifest cancelled.", () => cancelOpen = false);
    private Task CloseAsync() => Run(() => Api.CloseManifestAsync(Id, new CloseManifestRequest(Outstanding > 0)), Outstanding > 0 ? "Manifest closed. Missing shipments are under investigation." : "Manifest closed.", () => closeOpen = false);

    private void OpenClose()
    {
        shortagesConfirmed = false;
        closeOpen = true;
    }

    private async Task Run(Func<Task> action, string success, Action? onDone = null)
    {
        if (busy) return;
        busy = true;
        actionProblem = null;
        try
        {
            await action();
            onDone?.Invoke();
            Toasts.Success(success);
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            onDone?.Invoke();
            actionProblem = ApiProblem.From(ex);
            await ReloadAsync();
        }
        finally { busy = false; }
    }

    private static string City(string city) => city.Split(',')[0];
}
