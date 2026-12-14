using CourierTracking.Contracts;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Public;

public partial class Track
{
    [Inject] private PublicTrackingClient Tracking { get; set; } = default!;
    [Inject] private TrackingLiveUpdates Live { get; set; } = default!;
    [Inject] private NavigationManager Navigation { get; set; } = default!;

    /// <summary>Tracking number from the route (/track/{Number}). Shareable and bookmarkable.</summary>
    [Parameter] public string? Number { get; set; }

    /// <summary>Fallback for the no-JavaScript search form (GET /track?q=...).</summary>
    [SupplyParameterFromQuery(Name = "q")] public string? Query { get; set; }

    /// <summary>Legacy links from earlier versions (/track?id=...).</summary>
    [SupplyParameterFromQuery(Name = "id")] public string? LegacyId { get; set; }

    [CascadingParameter(Name = "ClientAddress")] public string? ClientAddress { get; set; }

    /// <summary>
    /// Carried from the prerender to the interactive render so the API is called once per page load,
    /// not twice (which would also count twice against the visitor's rate limit).
    /// </summary>
    [PersistentState] public TrackingViewState? View { get; set; }

    private string? loadedFor;
    private bool loading;
    private bool highlightUpdate;
    private string announcement = "";
    private LiveConnectionState liveState;
    private string? subscribedNumber;
    private IAsyncDisposable? subscription;
    private CancellationTokenSource? loadCts;
    private bool disposed;

    private string PageTitleText => View?.Kind == TrackingViewKind.Found && View.Shipment is { } s
        ? $"{s.TrackingNumber} · {s.StatusTitle} | Track Shipment"
        : "Track Shipment | CourierTracking";

    protected override void OnInitialized()
    {
        liveState = Live.State;
        Live.StateChanged += OnLiveStateChanged;
    }

    protected override async Task OnParametersSetAsync()
    {
        if (Number is null)
        {
            var requested = !string.IsNullOrWhiteSpace(Query) ? Query : LegacyId;
            if (!string.IsNullOrWhiteSpace(requested))
            {
                // Plain form submission before interactivity: redirect to the canonical, shareable URL.
                if (CourierTracking.Domain.TrackingNumber.TryNormalize(requested, out var fromQuery))
                {
                    Navigation.NavigateTo($"/track/{Uri.EscapeDataString(fromQuery)}", replace: true);
                    return;
                }
                View = new TrackingViewState(TrackingViewKind.InvalidNumber, requested.Trim());
                loadedFor = null;
                return;
            }

            View = null;
            loadedFor = null;
            await StopLiveUpdatesAsync();
            return;
        }

        if (Number == loadedFor) return;
        loadedFor = Number;

        // Already loaded during prerender (restored via [PersistentState]) for this same number.
        if (View is not null && CourierTracking.Domain.TrackingNumber.TryNormalize(Number, out var normalized) && View.Number == normalized)
            return;

        await LoadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!RendererInfo.IsInteractive || disposed) return;

        // Follow live updates only for shipments that can still change.
        var wanted = View is { Kind: TrackingViewKind.Found, Shipment: { IsTerminal: false } s } ? s.TrackingNumber : null;
        if (wanted == subscribedNumber) return;

        await StopLiveUpdatesAsync();
        if (wanted is null) return;

        subscribedNumber = wanted;
        subscription = await Live.SubscribeAsync(wanted, OnLiveUpdateAsync);
        liveState = Live.State;
        StateHasChanged();
    }

    private Task SearchAsync(string normalized)
    {
        if (normalized == Number && View is not null) return RefreshAsync();
        Navigation.NavigateTo($"/track/{Uri.EscapeDataString(normalized)}");
        return Task.CompletedTask;
    }

    private Task RefreshAsync() => Number is null ? Task.CompletedTask : LoadAsync();

    private async Task LoadAsync()
    {
        loadCts?.Cancel();
        loadCts?.Dispose();
        var cts = loadCts = new CancellationTokenSource();

        loading = true;
        highlightUpdate = false;
        try
        {
            var result = await Tracking.TrackAsync(Number, ClientAddress, cts.Token);
            if (cts.IsCancellationRequested) return;
            View = result;
            announcement = result.Kind == TrackingViewKind.Found && result.Shipment is { } s
                ? $"Shipment {s.TrackingNumber}: {s.StatusTitle}."
                : "Tracking information could not be shown.";
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            // Superseded by a newer search.
        }
        finally
        {
            if (ReferenceEquals(cts, loadCts)) loading = false;
        }
    }

    private Task OnLiveUpdateAsync(PublicTrackingDto update) => InvokeAsync(() =>
    {
        if (disposed || View?.Shipment?.TrackingNumber != update.TrackingNumber) return;
        View = View with { Shipment = update };
        highlightUpdate = true;
        announcement = $"Tracking updated: {update.StatusTitle}.";
        StateHasChanged();
    });

    private void OnLiveStateChanged(LiveConnectionState state) => _ = InvokeAsync(() =>
    {
        if (disposed) return;
        liveState = state;
        StateHasChanged();
    });

    private async Task StopLiveUpdatesAsync()
    {
        var current = subscription;
        subscription = null;
        subscribedNumber = null;
        if (current is not null) await current.DisposeAsync();
    }

    public async ValueTask DisposeAsync()
    {
        disposed = true;
        Live.StateChanged -= OnLiveStateChanged;
        loadCts?.Cancel();
        loadCts?.Dispose();
        await StopLiveUpdatesAsync();
    }
}
