using CourierTracking.Contracts;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Tracking;

/// <summary>Customer-facing presentation rules for one shipment status.</summary>
/// <param name="Stage">Journey stage this status belongs to, or <c>null</c> for statuses outside the normal journey.</param>
public sealed record TrackingStatusDefinition(
    ShipmentStatus Status,
    string Title,
    string EventDescription,
    string Headline,
    string Tone,
    string Icon,
    TrackingStage? Stage,
    bool IsException,
    bool IsTerminal);

/// <summary>A milestone in the standard delivery journey.</summary>
public sealed record TrackingStage(int Order, string Code, string Title, string Icon);

/// <summary>
/// Single source of truth for how shipment statuses are presented publicly.
/// Public text is standardised here rather than taken from operator-entered event descriptions,
/// which may contain recipient names or internal notes (e.g. the POD event "Delivered to {name}").
/// </summary>
public static class TrackingStatusCatalog
{
    public static readonly TrackingStage Booked = new(0, "Booked", "Booked", "package");
    public static readonly TrackingStage PickedUp = new(1, "PickedUp", "Picked up", "pickup");
    public static readonly TrackingStage InTransit = new(2, "InTransit", "In transit", "truck");
    public static readonly TrackingStage OutForDelivery = new(3, "OutForDelivery", "Out for delivery", "delivery");
    public static readonly TrackingStage Delivered = new(4, "Delivered", "Delivered", "check");

    /// <summary>Journey stages in order. Hub scans (received at origin, arrived at destination) show within the picked-up and in-transit stages.</summary>
    public static IReadOnlyList<TrackingStage> Stages { get; } = [Booked, PickedUp, InTransit, OutForDelivery, Delivered];

    private static readonly Dictionary<ShipmentStatus, TrackingStatusDefinition> Definitions = new[]
    {
        new TrackingStatusDefinition(ShipmentStatus.Booked, "Shipment booked",
            "Shipment details received. Awaiting pickup.",
            "Your shipment has been booked and is awaiting pickup.",
            TrackingTones.Info, "package", Booked, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.PickedUp, "Picked up",
            "Shipment picked up from the sender.",
            "Your shipment has been picked up and will be dispatched soon.",
            TrackingTones.Info, "pickup", PickedUp, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.InTransit, "In transit",
            "Shipment is moving through our network.",
            "Your shipment is on its way to the destination.",
            TrackingTones.Info, "truck", InTransit, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.OutForDelivery, "Out for delivery",
            "Shipment is out with a delivery agent.",
            "Your shipment is out for delivery.",
            TrackingTones.Info, "delivery", OutForDelivery, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.Delivered, "Delivered",
            "Shipment delivered.",
            "Your shipment has been delivered.",
            TrackingTones.Success, "check", Delivered, IsException: false, IsTerminal: true),
        new TrackingStatusDefinition(ShipmentStatus.DeliveryFailed, "Delivery attempted",
            "A delivery attempt was unsuccessful.",
            "A delivery attempt was unsuccessful. The shipment will be reattempted or returned.",
            TrackingTones.Warning, "alert", OutForDelivery, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.Returned, "Returned to origin",
            "Shipment returned to origin.",
            "This shipment has been returned to its origin.",
            TrackingTones.Danger, "undo", Stage: null, IsException: true, IsTerminal: true),
        new TrackingStatusDefinition(ShipmentStatus.Cancelled, "Cancelled",
            "Shipment booking cancelled.",
            "This shipment has been cancelled.",
            TrackingTones.Danger, "cancel", Stage: null, IsException: true, IsTerminal: true),

        // Phase 6: pickup, hub and exception statuses.
        new TrackingStatusDefinition(ShipmentStatus.PickupScheduled, "Pickup scheduled",
            "A pickup has been scheduled with the sender.",
            "A pickup has been scheduled. Your shipment will be collected from the sender.",
            TrackingTones.Info, "calendar", Booked, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.PickupFailed, "Pickup attempted",
            "The shipment could not be collected from the sender.",
            "We could not collect the shipment from the sender. The pickup will be rescheduled.",
            TrackingTones.Warning, "alert", PickedUp, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.ReceivedAtOrigin, "Received at origin hub",
            "Shipment received at the origin hub.",
            "Your shipment has reached our origin hub and will be dispatched soon.",
            TrackingTones.Info, "warehouse", PickedUp, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.ArrivedAtDestination, "Arrived at destination hub",
            "Shipment arrived at the destination hub.",
            "Your shipment has arrived at the destination hub and will be out for delivery soon.",
            TrackingTones.Info, "warehouse", InTransit, IsException: false, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.OnHold, "On hold",
            "Shipment placed on hold.",
            "Your shipment is on hold. It will continue as soon as the issue is resolved.",
            TrackingTones.Warning, "clock", Stage: null, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.AddressIssue, "Address issue",
            "We could not confirm the delivery address.",
            "We could not confirm the delivery address. Please contact customer support with your tracking number.",
            TrackingTones.Warning, "map-pin", Stage: null, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.Damaged, "Damage reported",
            "Damage reported. The shipment is being inspected.",
            "Damage has been reported on this shipment. It is being inspected and our team will contact the sender.",
            TrackingTones.Danger, "alert", Stage: null, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.Lost, "Under investigation",
            "We are locating this shipment.",
            "We are locating your shipment. Please contact customer support with your tracking number.",
            TrackingTones.Danger, "search", Stage: null, IsException: true, IsTerminal: false),
        new TrackingStatusDefinition(ShipmentStatus.ReturnInitiated, "Returning to sender",
            "Shipment is being returned to the sender.",
            "This shipment is being returned to the sender.",
            TrackingTones.Warning, "undo", Stage: null, IsException: true, IsTerminal: false),
    }.ToDictionary(x => x.Status);

    /// <summary>Returns the definition for a status; unknown future statuses get a neutral, non-journey fallback.</summary>
    public static TrackingStatusDefinition Get(ShipmentStatus status) =>
        Definitions.TryGetValue(status, out var definition)
            ? definition
            : new TrackingStatusDefinition(status, status.ToString(), "Shipment status updated.",
                "Your shipment status has been updated.", TrackingTones.Neutral, "info",
                Stage: null, IsException: false, IsTerminal: false);
}
