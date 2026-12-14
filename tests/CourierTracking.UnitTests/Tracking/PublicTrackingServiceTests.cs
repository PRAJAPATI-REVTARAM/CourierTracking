using CourierTracking.Application.Features.Tracking;
using CourierTracking.Domain;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;

namespace CourierTracking.UnitTests.Tracking;

public sealed class PublicTrackingServiceTests : IDisposable
{
    private readonly FakeReader reader = new();
    private readonly MemoryCache cache = new(new MemoryCacheOptions());
    private readonly TrackingLookupThrottle throttle;
    private readonly PublicTrackingService service;
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    public PublicTrackingServiceTests()
    {
        var options = Options.Create(new PublicTrackingOptions { LookupsPerWindow = 100, MaxNotFoundPerWindow = 3, CacheSeconds = 60 });
        throttle = new TrackingLookupThrottle(options);
        service = new PublicTrackingService(reader, cache, throttle, options, NullLogger<PublicTrackingService>.Instance);
        reader.Add(SnapshotBuilder.Journey(ShipmentStatus.Booked, ShipmentStatus.PickedUp));
    }

    [Fact]
    public async Task Finds_a_shipment_from_pasted_input()
    {
        var result = await service.TrackAsync(" crx-2026-000042 ", "client", ct);

        Assert.Equal(TrackingLookupOutcome.Found, result.Outcome);
        Assert.Equal("CRX2026000042", result.Shipment!.TrackingNumber);
        Assert.Equal("CRX2026000042", reader.LastQueried);
    }

    [Fact]
    public async Task Invalid_input_never_reaches_the_store()
    {
        var result = await service.TrackAsync("<script>", "client", ct);

        Assert.Equal(TrackingLookupOutcome.InvalidNumber, result.Outcome);
        Assert.Equal(0, reader.Calls);
    }

    [Fact]
    public async Task Repeated_misses_trigger_rate_limiting()
    {
        for (var i = 0; i < 3; i++)
            Assert.Equal(TrackingLookupOutcome.NotFound, (await service.TrackAsync($"CRX202600099{i}", "guesser", ct)).Outcome);

        var blocked = await service.TrackAsync("CRX2026000042", "guesser", ct);
        Assert.Equal(TrackingLookupOutcome.RateLimited, blocked.Outcome);
        Assert.NotNull(blocked.RetryAfter);

        // Another visitor is unaffected.
        Assert.Equal(TrackingLookupOutcome.Found, (await service.TrackAsync("CRX2026000042", "someone-else", ct)).Outcome);
    }

    [Fact]
    public async Task Found_shipments_are_cached_until_invalidated()
    {
        await service.TrackAsync("CRX2026000042", "client", ct);
        await service.TrackAsync("CRX2026000042", "client", ct);
        Assert.Equal(1, reader.Calls);

        reader.Add(SnapshotBuilder.Journey(ShipmentStatus.Booked, ShipmentStatus.PickedUp, ShipmentStatus.InTransit));
        service.Invalidate("crx2026000042");

        var refreshed = await service.TrackAsync("CRX2026000042", "client", ct);
        Assert.Equal(2, reader.Calls);
        Assert.Equal("InTransit", refreshed.Shipment!.Status);
    }

    [Fact]
    public async Task Not_found_results_are_not_cached_so_new_bookings_appear_immediately()
    {
        Assert.Equal(TrackingLookupOutcome.NotFound, (await service.TrackAsync("CRX2026000100", "client", ct)).Outcome);

        reader.Add(SnapshotBuilder.Journey(ShipmentStatus.Booked) with { TrackingNumber = "CRX2026000100" });

        Assert.Equal(TrackingLookupOutcome.Found, (await service.TrackAsync("CRX2026000100", "client", ct)).Outcome);
    }

    [Fact]
    public async Task Store_failures_are_reported_as_unavailable_without_details()
    {
        reader.Failure = new InvalidOperationException("Login failed for user 'sa'. Server=10.0.0.5");

        var result = await service.TrackAsync("CRX2026000042", "client", ct);

        Assert.Equal(TrackingLookupOutcome.Unavailable, result.Outcome);
        Assert.Null(result.Shipment);
    }

    [Fact]
    public async Task GetLatest_bypasses_the_cache()
    {
        await service.TrackAsync("CRX2026000042", "client", ct);
        reader.Add(SnapshotBuilder.Journey(ShipmentStatus.Booked, ShipmentStatus.PickedUp, ShipmentStatus.InTransit));

        var latest = await service.GetLatestAsync("CRX2026000042", ct);

        Assert.Equal("InTransit", latest!.Status);
    }

    public void Dispose()
    {
        throttle.Dispose();
        cache.Dispose();
    }

    private sealed class FakeReader : IPublicTrackingReader
    {
        private readonly Dictionary<string, TrackingSnapshot> snapshots = new();
        public int Calls { get; private set; }
        public string? LastQueried { get; private set; }
        public Exception? Failure { get; set; }

        public void Add(TrackingSnapshot snapshot) => snapshots[snapshot.TrackingNumber] = snapshot;

        public Task<TrackingSnapshot?> FindAsync(string normalizedTrackingNumber, CancellationToken ct)
        {
            Calls++;
            LastQueried = normalizedTrackingNumber;
            if (Failure is not null) throw Failure;
            return Task.FromResult(snapshots.GetValueOrDefault(normalizedTrackingNumber));
        }
    }
}
