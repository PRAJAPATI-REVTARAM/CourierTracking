using CourierTracking.Domain;

namespace CourierTracking.Infrastructure;

/// <summary>Operational staff assignments for pickup and final-mile delivery.</summary>
public sealed class ShipmentAssignment
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ShipmentId { get; set; }
    public string? PickupStaffId { get; set; }
    public string? DeliveryAgentId { get; set; }
    public DateTime? PickupScheduledUtc { get; set; }
    public DateTime? PickedUpUtc { get; set; }
    public DateTime? DispatchedUtc { get; set; }
    public DateTime? OutForDeliveryUtc { get; set; }
    public DateTime UpdatedUtc { get; set; } = DateTime.UtcNow;
    public Shipment Shipment { get; set; } = null!;
    public AppUser? PickupStaff { get; set; }
    public AppUser? DeliveryAgent { get; set; }
}

/// <summary>Minimal POD metadata. Store uploaded files in private object/file storage and save only an opaque storage key here.</summary>
public sealed class ProofOfDelivery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ShipmentId { get; set; }
    public string RecipientName { get; set; } = "";
    public string? DeliveryNotes { get; set; }
    public string? ProofStorageKey { get; set; }
    public string RecordedByUserId { get; set; } = "";
    public DateTime ReceivedUtc { get; set; } = DateTime.UtcNow;
    /// <summary>Recipient's relationship to the addressee (a <c>RecipientRelationship</c> name). Phase 6.</summary>
    public string? Relationship { get; set; }
    /// <summary>The recipient confirmed the delivery with the one-time code. Phase 6.</summary>
    public bool OtpVerified { get; set; }
    /// <summary>Cash collected for a COD shipment, as confirmed by the agent. Phase 6; reconciled by billing in Phase 7.</summary>
    public decimal? CodCollected { get; set; }
    public Shipment Shipment { get; set; } = null!;
    public AppUser RecordedBy { get; set; } = null!;
    public ICollection<ProofOfDeliveryFile> Files { get; set; } = new List<ProofOfDeliveryFile>();
}
