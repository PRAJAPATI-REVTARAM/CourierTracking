using System.ComponentModel.DataAnnotations;

namespace CourierTracking.Application.Features.Tracking;

/// <summary>Configuration section <c>PublicTracking</c>.</summary>
public sealed class PublicTrackingOptions
{
    public const string SectionName = "PublicTracking";

    /// <summary>Maximum tracking lookups per client within <see cref="LookupWindowSeconds"/>.</summary>
    [Range(1, 10_000)] public int LookupsPerWindow { get; set; } = 30;
    [Range(1, 3_600)] public int LookupWindowSeconds { get; set; } = 60;

    /// <summary>
    /// Anti-enumeration guard: after this many "not found" (or invalid) lookups within
    /// <see cref="NotFoundWindowSeconds"/>, the client is blocked from further lookups until the window resets.
    /// </summary>
    [Range(1, 10_000)] public int MaxNotFoundPerWindow { get; set; } = 10;
    [Range(1, 86_400)] public int NotFoundWindowSeconds { get; set; } = 600;

    /// <summary>Server-side cache lifetime of a found shipment. Entries are evicted immediately when the shipment changes.</summary>
    [Range(0, 3_600)] public int CacheSeconds { get; set; } = 15;

    /// <summary>Maximum tracking numbers one SignalR connection may follow at once.</summary>
    [Range(1, 10_000)] public int MaxSubscriptionsPerConnection { get; set; } = 20;
}
