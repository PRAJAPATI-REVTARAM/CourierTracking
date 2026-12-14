using CourierTracking.Contracts;
using CourierTracking.Domain;
using Microsoft.AspNetCore.SignalR.Client;

namespace CourierTracking.Web.Services;

public enum LiveConnectionState
{
    Disabled,
    Idle,
    Connecting,
    Connected,
    Reconnecting,
    Offline,
}

/// <summary>
/// Singleton relay between the API tracking hub and Blazor circuits.
/// One authenticated server-to-server SignalR connection carries updates for every shipment
/// currently open in any visitor's browser; subscriptions are reference-counted per tracking number.
/// If the API hub is unreachable, pages keep working and show the last recorded event.
/// </summary>
public sealed class TrackingLiveUpdates : IAsyncDisposable
{
    private static readonly TimeSpan[] ReconnectDelays =
        [TimeSpan.Zero, TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(5), TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(30)];

    private readonly ILogger<TrackingLiveUpdates> logger;
    private readonly HubConnection? connection;
    private readonly Dictionary<string, List<Func<PublicTrackingDto, Task>>> handlers = new(StringComparer.Ordinal);
    private readonly Lock gate = new();
    private readonly SemaphoreSlim startLock = new(1, 1);
    private readonly CancellationTokenSource shutdown = new();
    private int retryLoopRunning;

    public TrackingLiveUpdates(IConfiguration configuration, ApiTokenFactory tokens, ILogger<TrackingLiveUpdates> logger)
    {
        this.logger = logger;
        if (!configuration.GetValue("PublicTracking:LiveUpdates:Enabled", true))
        {
            State = LiveConnectionState.Disabled;
            return;
        }

        var hubUrl = new Uri(new Uri(configuration["Api:BaseUrl"] ?? "https://localhost:7282"), TrackingHubContract.Path);
        connection = new HubConnectionBuilder()
            .WithUrl(hubUrl, o => o.AccessTokenProvider = () => Task.FromResult<string?>(tokens.CreateTrackingRelayToken()))
            .WithAutomaticReconnect(new ForeverRetryPolicy())
            .Build();

        connection.On<PublicTrackingDto>(TrackingHubContract.TrackingUpdated, DispatchAsync);
        connection.Reconnecting += _ => { SetState(LiveConnectionState.Reconnecting); return Task.CompletedTask; };
        connection.Reconnected += async _ => { SetState(LiveConnectionState.Connected); await ResubscribeAllAsync(); };
        connection.Closed += _ => { SetState(LiveConnectionState.Offline); StartRetryLoop(); return Task.CompletedTask; };
    }

    public LiveConnectionState State { get; private set; } = LiveConnectionState.Idle;

    /// <summary>Raised on connection state changes. Handlers run on SignalR threads: marshal to the renderer.</summary>
    public event Action<LiveConnectionState>? StateChanged;

    /// <summary>Follows a tracking number. Dispose the result to stop. Never throws for connectivity problems.</summary>
    public async Task<IAsyncDisposable> SubscribeAsync(string trackingNumber, Func<PublicTrackingDto, Task> onUpdate)
    {
        if (connection is null || !TrackingNumber.TryNormalize(trackingNumber, out var number))
            return NoopSubscription.Instance;

        bool first;
        lock (gate)
        {
            if (!handlers.TryGetValue(number, out var list)) handlers[number] = list = [];
            list.Add(onUpdate);
            first = list.Count == 1;
        }

        if (await EnsureConnectedAsync() && first)
            await InvokeHubAsync(TrackingHubContract.Subscribe, number);

        return new Subscription(this, number, onUpdate);
    }

    private async Task UnsubscribeAsync(string number, Func<PublicTrackingDto, Task> onUpdate)
    {
        bool last;
        lock (gate)
        {
            if (!handlers.TryGetValue(number, out var list) || !list.Remove(onUpdate)) return;
            last = list.Count == 0;
            if (last) handlers.Remove(number);
        }

        if (last && connection?.State == HubConnectionState.Connected)
            await InvokeHubAsync(TrackingHubContract.Unsubscribe, number);
    }

    private async Task<bool> EnsureConnectedAsync()
    {
        if (connection is null) return false;
        if (connection.State == HubConnectionState.Connected) return true;
        if (connection.State != HubConnectionState.Disconnected) return false; // (re)connecting: resubscribe happens on success.

        await startLock.WaitAsync(shutdown.Token);
        try
        {
            if (connection.State == HubConnectionState.Connected) return true;
            if (connection.State != HubConnectionState.Disconnected) return false;

            SetState(LiveConnectionState.Connecting);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(shutdown.Token);
            timeout.CancelAfter(TimeSpan.FromSeconds(5));
            await connection.StartAsync(timeout.Token);
            SetState(LiveConnectionState.Connected);
            await ResubscribeAllAsync();
            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !shutdown.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Live tracking hub unavailable; pages will show the last recorded event.");
            SetState(LiveConnectionState.Offline);
            StartRetryLoop();
            return false;
        }
        finally
        {
            startLock.Release();
        }
    }

    /// <summary>Initial-connect failures are not covered by automatic reconnect, so retry in the background while anyone is watching.</summary>
    private void StartRetryLoop()
    {
        if (Interlocked.CompareExchange(ref retryLoopRunning, 1, 0) != 0) return; // already running
        _ = Task.Run(async () =>
        {
            try
            {
                var delay = TimeSpan.FromSeconds(5);
                while (!shutdown.IsCancellationRequested && HasSubscribers && connection?.State == HubConnectionState.Disconnected)
                {
                    await Task.Delay(delay, shutdown.Token);
                    if (await EnsureConnectedAsync()) return; // a failure here re-enters StartRetryLoop, which no-ops while we run
                    delay = TimeSpan.FromSeconds(Math.Min(delay.TotalSeconds * 2, 60));
                }
            }
            catch (OperationCanceledException) { }
            finally { Interlocked.Exchange(ref retryLoopRunning, 0); }
        });
    }

    private bool HasSubscribers { get { lock (gate) return handlers.Count > 0; } }

    private async Task ResubscribeAllAsync()
    {
        string[] numbers;
        lock (gate) numbers = [.. handlers.Keys];
        foreach (var number in numbers) await InvokeHubAsync(TrackingHubContract.Subscribe, number);
    }

    private async Task InvokeHubAsync(string method, string number)
    {
        try
        {
            if (connection?.State == HubConnectionState.Connected)
                await connection.InvokeAsync(method, number, shutdown.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !shutdown.IsCancellationRequested)
        {
            logger.LogWarning(ex, "Tracking hub {Method} failed for {TrackingNumber}", method, number);
        }
    }

    private async Task DispatchAsync(PublicTrackingDto update)
    {
        Func<PublicTrackingDto, Task>[] targets;
        lock (gate)
        {
            if (!handlers.TryGetValue(update.TrackingNumber, out var list)) return;
            targets = [.. list];
        }

        foreach (var target in targets)
        {
            try { await target(update); }
            catch (Exception ex) { logger.LogWarning(ex, "Tracking update handler failed for {TrackingNumber}", update.TrackingNumber); }
        }
    }

    private void SetState(LiveConnectionState state)
    {
        if (State == state) return;
        State = state;
        StateChanged?.Invoke(state);
    }

    public async ValueTask DisposeAsync()
    {
        await shutdown.CancelAsync();
        if (connection is not null) await connection.DisposeAsync();
        shutdown.Dispose();
        startLock.Dispose();
    }

    private sealed class ForeverRetryPolicy : IRetryPolicy
    {
        public TimeSpan? NextRetryDelay(RetryContext retryContext) =>
            ReconnectDelays[Math.Min(retryContext.PreviousRetryCount, ReconnectDelays.Length - 1)];
    }

    private sealed class Subscription(TrackingLiveUpdates owner, string number, Func<PublicTrackingDto, Task> handler) : IAsyncDisposable
    {
        private int disposed;
        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref disposed, 1) == 0)
                await owner.UnsubscribeAsync(number, handler);
        }
    }

    private sealed class NoopSubscription : IAsyncDisposable
    {
        public static readonly NoopSubscription Instance = new();
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
