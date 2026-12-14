using CourierTracking.Application.Features.Tracking;
using Microsoft.Extensions.Options;

namespace CourierTracking.UnitTests.Tracking;

public sealed class TrackingLookupThrottleTests
{
    private static TrackingLookupThrottle Create(int lookups = 3, int misses = 2) =>
        new(Options.Create(new PublicTrackingOptions
        {
            LookupsPerWindow = lookups,
            LookupWindowSeconds = 60,
            MaxNotFoundPerWindow = misses,
            NotFoundWindowSeconds = 600,
        }));

    [Fact]
    public void Allows_lookups_up_to_the_limit_then_refuses_with_retry_after()
    {
        using var throttle = Create(lookups: 3);

        Assert.Null(throttle.TryBeginLookup("203.0.113.10"));
        Assert.Null(throttle.TryBeginLookup("203.0.113.10"));
        Assert.Null(throttle.TryBeginLookup("203.0.113.10"));

        var retryAfter = throttle.TryBeginLookup("203.0.113.10");
        Assert.NotNull(retryAfter);
        Assert.True(retryAfter > TimeSpan.Zero);
    }

    [Fact]
    public void Exhausting_the_miss_allowance_blocks_all_further_lookups()
    {
        using var throttle = Create(lookups: 100, misses: 2);
        const string client = "198.51.100.4";

        throttle.RecordMiss(client);
        Assert.Null(throttle.TryBeginLookup(client)); // one miss left
        throttle.RecordMiss(client);

        Assert.NotNull(throttle.TryBeginLookup(client)); // enumeration guard engaged
    }

    [Fact]
    public void Clients_are_limited_independently()
    {
        using var throttle = Create(lookups: 1, misses: 1);

        Assert.Null(throttle.TryBeginLookup("client-a"));
        Assert.NotNull(throttle.TryBeginLookup("client-a"));
        throttle.RecordMiss("client-a");

        Assert.Null(throttle.TryBeginLookup("client-b"));
    }
}
