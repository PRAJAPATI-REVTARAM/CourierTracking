using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Tracking;

/// <summary>
/// Minimal read model loaded for anonymous tracking. It carries no personal data and no
/// free-text event descriptions, so nothing sensitive can reach the public DTO by accident.
/// </summary>
public sealed record TrackingSnapshot(
    string TrackingNumber,
    ShipmentStatus Status,
    string OriginCity,
    string DestinationCity,
    DateTime BookedUtc,
    DateTime? DeliveredUtc,
    IReadOnlyList<TrackingSnapshotEvent> Events,
    ServiceType ServiceType = ServiceType.Standard,
    int PackageCount = 1,
    DateOnly? ExpectedDeliveryDate = null,
    ShipmentStatus? HeldFromStatus = null,
    bool IsRunningLate = false);

public sealed record TrackingSnapshotEvent(ShipmentStatus Status, string Location, DateTime OccurredUtc);
