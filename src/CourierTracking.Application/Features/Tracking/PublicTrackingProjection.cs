using CourierTracking.Contracts;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Tracking;

/// <summary>Builds the public-safe tracking DTO from a <see cref="TrackingSnapshot"/>.</summary>
public static class PublicTrackingProjection
{
    public static PublicTrackingDto Build(TrackingSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        // Chronological order. Events written in the same transaction can share a timestamp,
        // so the status sequence is used as a deterministic tie-breaker.
        var ordered = snapshot.Events
            .OrderBy(e => e.OccurredUtc)
            .ThenBy(e => (int)e.Status)
            .ToList();

        var current = TrackingStatusCatalog.Get(snapshot.Status);
        var lastUpdated = ordered.Count > 0 ? ordered[^1].OccurredUtc : snapshot.BookedUtc;

        var events = ordered.Select((e, index) =>
        {
            var definition = TrackingStatusCatalog.Get(e.Status);
            return new PublicTrackingEventDto(
                e.Status.ToString(),
                definition.Title,
                definition.EventDescription,
                string.IsNullOrWhiteSpace(e.Location) ? null : e.Location.Trim(),
                AsUtc(e.OccurredUtc),
                definition.Tone,
                definition.Icon,
                definition.IsException,
                IsLatest: index == ordered.Count - 1);
        }).ToList();

        return new PublicTrackingDto(
            snapshot.TrackingNumber,
            snapshot.Status.ToString(),
            current.Title,
            current.Headline,
            current.Tone,
            current.IsException,
            current.IsTerminal,
            snapshot.OriginCity,
            snapshot.DestinationCity,
            AsUtc(snapshot.BookedUtc),
            snapshot.DeliveredUtc is { } delivered ? AsUtc(delivered) : null,
            AsUtc(lastUpdated),
            BuildStages(current, snapshot.HeldFromStatus, ordered),
            events,
            ServiceTitle(snapshot.ServiceType),
            snapshot.PackageCount,
            snapshot.ExpectedDeliveryDate,
            snapshot.IsRunningLate && !current.IsTerminal);
    }

    /// <summary>Customer-facing service name.</summary>
    public static string ServiceTitle(ServiceType service) => service switch
    {
        ServiceType.SameDay => "Same day",
        ServiceType.Express => "Express",
        ServiceType.Economy => "Economy",
        _ => "Standard",
    };

    private static List<PublicTrackingStageDto> BuildStages(TrackingStatusDefinition current, ShipmentStatus? heldFrom, List<TrackingSnapshotEvent> ordered)
    {
        // An exception (on hold, address issue, damaged, lost) pauses the journey where it was: show it at that stage.
        if (current.Stage is null && ShipmentLifecycle.IsHold(current.Status) && heldFrom is { } previous &&
            TrackingStatusCatalog.Get(previous).Stage is { } pausedAt)
            current = current with { Stage = pausedAt, IsException = true };

        // First time each journey stage was reached, from recorded events only (never inferred).
        var reached = new Dictionary<string, DateTime>();
        foreach (var e in ordered)
        {
            var definition = TrackingStatusCatalog.Get(e.Status);
            if (definition.Stage is { } stage && !definition.IsException)
                reached.TryAdd(stage.Code, AsUtc(e.OccurredUtc));
        }

        var stages = TrackingStatusCatalog.Stages;
        var result = new List<PublicTrackingStageDto>(stages.Count);

        if (current.Stage is null)
        {
            // Off-journey outcome (cancelled, returning, returned, or an exception without a known stage):
            // show how far the shipment got; the rest is skipped.
            var furthest = stages.Where(s => reached.ContainsKey(s.Code)).Select(s => s.Order).DefaultIfEmpty(-1).Max();
            foreach (var s in stages)
                result.Add(Stage(s, s.Order <= furthest ? TrackingStageStates.Completed : TrackingStageStates.Skipped, reached));
            return result;
        }

        var currentOrder = current.Stage.Order;
        foreach (var s in stages)
        {
            var state = s.Order < currentOrder ? TrackingStageStates.Completed
                : s.Order > currentOrder ? TrackingStageStates.Pending
                : current.IsException ? TrackingStageStates.Exception
                : current.IsTerminal ? TrackingStageStates.Completed
                : TrackingStageStates.Current;
            result.Add(Stage(s, state, reached));
        }
        return result;
    }

    private static PublicTrackingStageDto Stage(TrackingStage stage, string state, Dictionary<string, DateTime> reached) =>
        new(stage.Code, stage.Title, stage.Icon, state,
            state is TrackingStageStates.Pending or TrackingStageStates.Skipped ? null
                : reached.TryGetValue(stage.Code, out var at) ? at : null);

    /// <summary>SQL Server <c>datetime2</c> values come back as <see cref="DateTimeKind.Unspecified"/>; all stored values are UTC.</summary>
    private static DateTime AsUtc(DateTime value) =>
        value.Kind == DateTimeKind.Utc ? value : DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
