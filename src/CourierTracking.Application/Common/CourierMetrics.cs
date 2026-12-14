using System.Diagnostics;
using System.Diagnostics.Metrics;

namespace CourierTracking.Application.Common;

/// <summary>
/// Business metrics, published on the "CourierTracking" meter. They cost nothing until a listener is attached; the hosts
/// attach OpenTelemetry when an OTLP endpoint is configured, and <c>dotnet-counters monitor -n CourierTracking.Api
/// --counters CourierTracking</c> works without any configuration. Tags are kept low-cardinality (no tracking numbers,
/// branch ids or user ids).
/// </summary>
public static class CourierMetrics
{
    public const string MeterName = "CourierTracking";
    public static readonly Meter Meter = new(MeterName, "1.0");

    private static readonly Counter<long> TrackingLookups = Meter.CreateCounter<long>(
        "courier.tracking.lookups", unit: "{lookup}", description: "Public tracking lookups, by outcome.");
    private static readonly Counter<long> ShipmentsBooked = Meter.CreateCounter<long>(
        "courier.shipments.booked", unit: "{shipment}", description: "Shipments booked.");
    private static readonly Counter<long> NotificationsSent = Meter.CreateCounter<long>(
        "courier.notifications.attempts", unit: "{attempt}", description: "Customer notification send attempts, by channel and outcome.");
    private static readonly Histogram<double> NotificationDuration = Meter.CreateHistogram<double>(
        "courier.notifications.duration", unit: "ms", description: "Time the email or SMS provider took to accept a message.");

    public static void TrackingLookup(string outcome) =>
        TrackingLookups.Add(1, new KeyValuePair<string, object?>("outcome", outcome));

    public static void ShipmentBooked() => ShipmentsBooked.Add(1);

    public static void NotificationAttempt(string channel, bool succeeded, bool permanentFailure, double elapsedMs)
    {
        var tags = new TagList
        {
            { "channel", channel },
            { "outcome", succeeded ? "sent" : permanentFailure ? "failed" : "retry" },
        };
        NotificationsSent.Add(1, tags);
        NotificationDuration.Record(elapsedMs, new KeyValuePair<string, object?>("channel", channel));
    }
}
