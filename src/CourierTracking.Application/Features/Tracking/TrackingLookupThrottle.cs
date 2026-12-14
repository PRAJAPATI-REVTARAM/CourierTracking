using System.Threading.RateLimiting;
using Microsoft.Extensions.Options;

namespace CourierTracking.Application.Features.Tracking;

/// <summary>
/// Per-client throttling for anonymous tracking lookups. Register as a singleton.
/// Two independent fixed windows apply:
/// <list type="bullet">
/// <item>a general lookup allowance (e.g. 30/minute), and</item>
/// <item>an anti-enumeration allowance of misses (e.g. 10 not-found per 10 minutes). Once used up,
/// every lookup from that client is refused until the window resets, which makes guessing
/// sequential tracking numbers impractical.</item>
/// </list>
/// In-memory and per-process: with several API instances, enforce an equivalent limit at the gateway
/// or move these counters to a distributed store.
/// </summary>
public sealed class TrackingLookupThrottle : IDisposable
{
    private readonly PartitionedRateLimiter<string> lookups;
    private readonly PartitionedRateLimiter<string> misses;

    public TrackingLookupThrottle(IOptions<PublicTrackingOptions> options)
    {
        var o = options.Value;
        lookups = CreateFixedWindow(o.LookupsPerWindow, TimeSpan.FromSeconds(o.LookupWindowSeconds));
        misses = CreateFixedWindow(o.MaxNotFoundPerWindow, TimeSpan.FromSeconds(o.NotFoundWindowSeconds));
    }

    /// <summary>Consumes one lookup permit. Returns <c>null</c> when allowed, otherwise the suggested retry delay.</summary>
    public TimeSpan? TryBeginLookup(string clientKey)
    {
        var key = Key(clientKey);

        // Probe without consuming: permitCount 0 succeeds only while miss permits remain.
        using (var missProbe = misses.AttemptAcquire(key, 0))
        {
            if (!missProbe.IsAcquired) return RetryAfter(missProbe);
        }

        using var lease = lookups.AttemptAcquire(key);
        return lease.IsAcquired ? null : RetryAfter(lease);
    }

    /// <summary>Records a not-found or invalid lookup against the client's anti-enumeration allowance.</summary>
    public void RecordMiss(string clientKey)
    {
        using var _ = misses.AttemptAcquire(Key(clientKey));
    }

    public void Dispose()
    {
        lookups.Dispose();
        misses.Dispose();
    }

    private static string Key(string? clientKey) => string.IsNullOrWhiteSpace(clientKey) ? "unknown" : clientKey;

    private static TimeSpan RetryAfter(RateLimitLease lease) =>
        lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter) && retryAfter > TimeSpan.Zero
            ? retryAfter
            : TimeSpan.FromSeconds(30);

    private static PartitionedRateLimiter<string> CreateFixedWindow(int permits, TimeSpan window) =>
        PartitionedRateLimiter.Create<string, string>(key => RateLimitPartition.GetFixedWindowLimiter(key, _ =>
            new FixedWindowRateLimiterOptions
            {
                PermitLimit = permits,
                Window = window,
                QueueLimit = 0,
                AutoReplenishment = true,
            }));
}
