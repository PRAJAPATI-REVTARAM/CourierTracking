using CourierTracking.Application.Features.Tracking;
using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Tracking;

/// <summary>Builds realistic tracking snapshots: each status recorded one hour after the previous one.</summary>
internal static class SnapshotBuilder
{
    public static readonly DateTime Start = new(2026, 3, 10, 4, 30, 0, DateTimeKind.Utc);

    public static TrackingSnapshot Journey(params ShipmentStatus[] history)
    {
        var events = history.Select((status, i) => new TrackingSnapshotEvent(status, LocationFor(status), Start.AddHours(i))).ToList();
        var current = history[^1];
        return new TrackingSnapshot("CRX2026000042", current, "Gurugram, Haryana, India", "Jaipur, Rajasthan, India",
            Start, current == ShipmentStatus.Delivered ? events[^1].OccurredUtc : null, events);
    }

    private static string LocationFor(ShipmentStatus status) => status switch
    {
        ShipmentStatus.Booked or ShipmentStatus.PickedUp => "Gurugram",
        ShipmentStatus.InTransit => "Gurugram Hub",
        _ => "Jaipur",
    };
}
