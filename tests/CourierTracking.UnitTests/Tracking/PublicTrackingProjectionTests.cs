using System.Text.Json;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using CourierTracking.Domain;
using static CourierTracking.Domain.ShipmentStatus;

namespace CourierTracking.UnitTests.Tracking;

public sealed class PublicTrackingProjectionTests
{
    private static string[] States(PublicTrackingDto dto) => dto.Stages.Select(s => s.State).ToArray();

    [Fact]
    public void In_transit_shipment_shows_completed_current_and_pending_stages()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit));

        Assert.Equal(["completed", "completed", "current", "pending", "pending"], States(dto));
        Assert.Equal("InTransit", dto.Status);
        Assert.Equal("In transit", dto.StatusTitle);
        Assert.Equal(TrackingTones.Info, dto.StatusTone);
        Assert.False(dto.IsTerminal);
        Assert.Null(dto.Stages[3].ReachedUtc);
        Assert.Equal(SnapshotBuilder.Start.AddHours(2), dto.Stages[2].ReachedUtc);
    }

    [Fact]
    public void Delivered_shipment_completes_every_stage()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, Delivered));

        Assert.All(dto.Stages, s => Assert.Equal(TrackingStageStates.Completed, s.State));
        Assert.True(dto.IsTerminal);
        Assert.Equal(TrackingTones.Success, dto.StatusTone);
        Assert.NotNull(dto.DeliveredUtc);
    }

    [Fact]
    public void Failed_delivery_flags_the_out_for_delivery_stage_as_exception()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, DeliveryFailed));

        Assert.Equal(["completed", "completed", "completed", "exception", "pending"], States(dto));
        Assert.True(dto.IsException);
        Assert.False(dto.IsTerminal);
        Assert.Equal(TrackingTones.Warning, dto.StatusTone);
        // Reached time comes from the real out-for-delivery event, not the failure.
        Assert.Equal(SnapshotBuilder.Start.AddHours(3), dto.Stages[3].ReachedUtc);
    }

    [Fact]
    public void Retried_delivery_after_failure_is_current_again()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, DeliveryFailed, OutForDelivery));

        Assert.Equal(["completed", "completed", "completed", "current", "pending"], States(dto));
        Assert.Equal(6, dto.Events.Count);
        Assert.False(dto.IsException);
    }

    [Fact]
    public void Cancelled_shipment_marks_unreached_stages_as_skipped()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, Cancelled));

        Assert.Equal(["completed", "completed", "skipped", "skipped", "skipped"], States(dto));
        Assert.True(dto.IsTerminal);
        Assert.True(dto.IsException);
        Assert.Equal(TrackingTones.Danger, dto.StatusTone);
    }

    [Fact]
    public void Returned_shipment_keeps_the_furthest_stage_reached()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, DeliveryFailed, Returned));

        Assert.Equal(["completed", "completed", "completed", "completed", "skipped"], States(dto));
        Assert.Equal("Returned to origin", dto.StatusTitle);
    }

    [Fact]
    public void Events_are_chronological_with_only_the_last_marked_latest()
    {
        var snapshot = SnapshotBuilder.Journey(Booked, PickedUp, InTransit);
        // Store order is not guaranteed; the projection must sort.
        snapshot = snapshot with { Events = snapshot.Events.Reverse().ToList() };

        var dto = PublicTrackingProjection.Build(snapshot);

        Assert.Equal(["Booked", "PickedUp", "InTransit"], dto.Events.Select(e => e.Status));
        Assert.Equal([false, false, true], dto.Events.Select(e => e.IsLatest));
        Assert.Equal(SnapshotBuilder.Start.AddHours(2), dto.LastUpdatedUtc);
    }

    [Fact]
    public void Events_sharing_a_timestamp_are_ordered_by_status_sequence()
    {
        var at = SnapshotBuilder.Start;
        var snapshot = new TrackingSnapshot("CRX2026000042", InTransit, "Gurugram", "Delhi", at, null,
            [new(InTransit, "Hub", at), new(Booked, "Gurugram", at), new(PickedUp, "Gurugram", at)]);

        var dto = PublicTrackingProjection.Build(snapshot);

        Assert.Equal(["Booked", "PickedUp", "InTransit"], dto.Events.Select(e => e.Status));
    }

    [Fact]
    public void Timestamps_without_kind_are_returned_as_utc()
    {
        // SQL Server datetime2 values materialise as DateTimeKind.Unspecified.
        var unspecified = DateTime.SpecifyKind(SnapshotBuilder.Start, DateTimeKind.Unspecified);
        var snapshot = new TrackingSnapshot("CRX2026000042", Booked, "Gurugram", "Delhi", unspecified, null,
            [new(Booked, "Gurugram", unspecified)]);

        var dto = PublicTrackingProjection.Build(snapshot);

        Assert.Equal(DateTimeKind.Utc, dto.BookedUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, dto.Events[0].OccurredUtc.Kind);
        Assert.Equal(DateTimeKind.Utc, dto.LastUpdatedUtc.Kind);
    }

    [Fact]
    public void Public_text_is_standardised_not_operator_entered()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, Delivered));

        // The domain records "Delivered to {recipient}" for POD; the public view must use catalogue text.
        Assert.Equal("Shipment delivered.", dto.Events[^1].Description);
        Assert.All(dto.Events, e => Assert.Equal(TrackingStatusCatalog.Get(Enum.Parse<ShipmentStatus>(e.Status)).EventDescription, e.Description));
    }

    [Fact]
    public void Serialized_response_contains_no_personal_fields()
    {
        var json = JsonSerializer.Serialize(PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp)), JsonSerializerOptions.Web);
        using var document = JsonDocument.Parse(json);

        var names = new List<string>();
        Collect(document.RootElement, names);

        string[] forbidden = ["sender", "receiver", "recipient", "name", "phone", "mobile", "email", "address", "signature", "remark", "note", "staff", "agent", "branch", "proof"];
        foreach (var name in names)
            Assert.DoesNotContain(forbidden, f => name.Contains(f, StringComparison.OrdinalIgnoreCase));

        static void Collect(JsonElement element, List<string> names)
        {
            if (element.ValueKind == JsonValueKind.Object)
                foreach (var property in element.EnumerateObject()) { names.Add(property.Name); Collect(property.Value, names); }
            else if (element.ValueKind == JsonValueKind.Array)
                foreach (var item in element.EnumerateArray()) Collect(item, names);
        }
    }

    [Fact]
    public void Blank_locations_are_omitted()
    {
        var snapshot = new TrackingSnapshot("CRX2026000042", Booked, "Gurugram", "Delhi", SnapshotBuilder.Start, null,
            [new(Booked, "   ", SnapshotBuilder.Start)]);

        Assert.Null(PublicTrackingProjection.Build(snapshot).Events[0].Location);
    }

    [Fact]
    public void Every_shipment_status_has_a_public_definition()
    {
        foreach (var status in Enum.GetValues<ShipmentStatus>())
        {
            var definition = TrackingStatusCatalog.Get(status);
            Assert.False(string.IsNullOrWhiteSpace(definition.Title));
            Assert.NotEqual(status.ToString(), definition.EventDescription);
            Assert.NotEqual(TrackingTones.Neutral, definition.Tone); // neutral is reserved for the unknown-status fallback
        }
    }

    // ------------------------------------------------------------------ Phase 6 statuses

    [Fact]
    public void Pickup_scheduled_and_origin_hub_statuses_sit_on_their_journey_stage()
    {
        Assert.Equal(["current", "pending", "pending", "pending", "pending"],
            States(PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickupScheduled))));
        Assert.Equal(["completed", "current", "pending", "pending", "pending"],
            States(PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, ReceivedAtOrigin))));
        Assert.Equal(["completed", "completed", "current", "pending", "pending"],
            States(PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, ArrivedAtDestination))));
    }

    [Fact]
    public void Failed_pickup_flags_the_pickup_stage()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickupScheduled, PickupFailed));
        Assert.Equal(["completed", "exception", "pending", "pending", "pending"], States(dto));
        Assert.Equal("Pickup attempted", dto.StatusTitle);
    }

    [Fact]
    public void Exception_is_shown_at_the_stage_where_the_journey_paused()
    {
        var snapshot = SnapshotBuilder.Journey(Booked, PickedUp, InTransit, ArrivedAtDestination, AddressIssue) with { HeldFromStatus = ArrivedAtDestination };
        var dto = PublicTrackingProjection.Build(snapshot);

        Assert.Equal(["completed", "completed", "exception", "pending", "pending"], States(dto));
        Assert.True(dto.IsException);
        Assert.False(dto.IsTerminal);
        Assert.Equal("Address issue", dto.StatusTitle);
    }

    [Fact]
    public void Lost_shipment_uses_neutral_customer_wording()
    {
        var snapshot = SnapshotBuilder.Journey(Booked, PickedUp, InTransit, Lost) with { HeldFromStatus = InTransit };
        var dto = PublicTrackingProjection.Build(snapshot);
        Assert.Equal("Under investigation", dto.StatusTitle);
        Assert.DoesNotContain("lost", dto.StatusHeadline, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Returning_shipment_skips_the_rest_of_the_journey()
    {
        var dto = PublicTrackingProjection.Build(SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, DeliveryFailed, ReturnInitiated));
        Assert.Equal(["completed", "completed", "completed", "completed", "skipped"], States(dto));
        Assert.Equal("Returning to sender", dto.StatusTitle);
    }

    [Fact]
    public void Running_late_is_reported_only_while_the_shipment_is_still_moving()
    {
        var moving = SnapshotBuilder.Journey(Booked, PickedUp, InTransit) with { IsRunningLate = true };
        Assert.True(PublicTrackingProjection.Build(moving).IsRunningLate);

        var delivered = SnapshotBuilder.Journey(Booked, PickedUp, InTransit, OutForDelivery, Delivered) with { IsRunningLate = true };
        Assert.False(PublicTrackingProjection.Build(delivered).IsRunningLate);
    }
}
