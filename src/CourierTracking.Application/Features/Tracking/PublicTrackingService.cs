using CourierTracking.Application.Common;
using CourierTracking.Contracts;
using CourierTracking.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CourierTracking.Application.Features.Tracking;

public enum TrackingLookupOutcome
{
    Found,
    InvalidNumber,
    NotFound,
    RateLimited,
    Unavailable,
}

public sealed record TrackingLookupResult(
    TrackingLookupOutcome Outcome,
    PublicTrackingDto? Shipment = null,
    TimeSpan? RetryAfter = null,
    string? NormalizedNumber = null);

/// <summary>
/// Anonymous shipment tracking use case: validation, throttling, caching, and safe projection.
/// Infrastructure failures are reported as <see cref="TrackingLookupOutcome.Unavailable"/> and never expose internals.
/// </summary>
public sealed class PublicTrackingService(
    IPublicTrackingReader reader,
    IMemoryCache cache,
    TrackingLookupThrottle throttle,
    IOptions<PublicTrackingOptions> options,
    ILogger<PublicTrackingService> logger)
{
    public async Task<TrackingLookupResult> TrackAsync(string? rawTrackingNumber, string? clientKey, CancellationToken ct)
    {
        var result = await LookupAsync(rawTrackingNumber, clientKey, ct);
        CourierMetrics.TrackingLookup(result.Outcome switch
        {
            TrackingLookupOutcome.Found => "found",
            TrackingLookupOutcome.InvalidNumber => "invalid",
            TrackingLookupOutcome.NotFound => "not_found",
            TrackingLookupOutcome.RateLimited => "rate_limited",
            _ => "unavailable",
        });
        return result;
    }

    private async Task<TrackingLookupResult> LookupAsync(string? rawTrackingNumber, string? clientKey, CancellationToken ct)
    {
        var client = clientKey ?? "unknown";

        if (throttle.TryBeginLookup(client) is { } retryAfter)
        {
            logger.LogInformation("Public tracking lookup throttled for client {ClientKey}", client);
            return new TrackingLookupResult(TrackingLookupOutcome.RateLimited, RetryAfter: retryAfter);
        }

        if (!TrackingNumber.TryNormalize(rawTrackingNumber, out var number))
        {
            throttle.RecordMiss(client);
            return new TrackingLookupResult(TrackingLookupOutcome.InvalidNumber);
        }

        try
        {
            var shipment = await GetCachedAsync(number, ct);
            if (shipment is null)
            {
                throttle.RecordMiss(client);
                return new TrackingLookupResult(TrackingLookupOutcome.NotFound, NormalizedNumber: number);
            }

            return new TrackingLookupResult(TrackingLookupOutcome.Found, shipment, NormalizedNumber: number);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "Public tracking lookup failed for {TrackingNumber}", number);
            return new TrackingLookupResult(TrackingLookupOutcome.Unavailable, NormalizedNumber: number);
        }
    }

    /// <summary>
    /// Loads the latest public view straight from the store and refreshes the cache. Not throttled:
    /// used by the server-side update notifier, never directly by anonymous callers.
    /// </summary>
    public async Task<PublicTrackingDto?> GetLatestAsync(string trackingNumber, CancellationToken ct)
    {
        if (!TrackingNumber.TryNormalize(trackingNumber, out var number)) return null;
        Invalidate(number);
        return await GetCachedAsync(number, ct);
    }

    /// <summary>Evicts a cached tracking view after the shipment changes.</summary>
    public void Invalidate(string trackingNumber)
    {
        if (TrackingNumber.TryNormalize(trackingNumber, out var number))
            cache.Remove(CacheKey(number));
    }

    private async Task<PublicTrackingDto?> GetCachedAsync(string number, CancellationToken ct)
    {
        var key = CacheKey(number);
        if (cache.TryGetValue(key, out PublicTrackingDto? cached) && cached is not null) return cached;

        var snapshot = await reader.FindAsync(number, ct);
        if (snapshot is null) return null; // Misses are not cached so a newly booked shipment is visible immediately.

        var dto = PublicTrackingProjection.Build(snapshot);
        var seconds = options.Value.CacheSeconds;
        if (seconds > 0)
            cache.Set(key, dto, new MemoryCacheEntryOptions { AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(seconds), Size = 1 });
        return dto;
    }

    private static string CacheKey(string normalizedNumber) => "public-tracking:" + normalizedNumber;
}
