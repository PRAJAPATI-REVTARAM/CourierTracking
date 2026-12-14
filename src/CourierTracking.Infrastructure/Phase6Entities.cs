namespace CourierTracking.Infrastructure;

/// <summary>
/// A proof-of-delivery image (signature or photo). The bytes live in private file storage under
/// <see cref="StorageKey"/>, a server-generated key that is never derived from the uploaded file name. A file is staged
/// when uploaded and attached when the delivery is confirmed. Staged files that are never attached are deleted by a
/// background job.
/// </summary>
public sealed class ProofOfDeliveryFile
{
    public const int MaxStagedPerShipment = 12;

    public Guid Id { get; set; } = Guid.NewGuid();
    public Guid ShipmentId { get; set; }
    /// <summary><c>Signature</c> or <c>Photo</c> (see PodFileKinds).</summary>
    public string Kind { get; set; } = "";
    public string StorageKey { get; set; } = "";
    public string ContentType { get; set; } = "";
    public long SizeBytes { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public string UploadedByUserId { get; set; } = "";
    public DateTime UploadedUtc { get; set; } = DateTime.UtcNow;
    public Guid? ProofOfDeliveryId { get; set; }
    public DateTime? AttachedUtc { get; set; }
    public ProofOfDelivery? ProofOfDelivery { get; set; }
}

/// <summary>Per-key counters for document numbers such as dispatch manifests (MF-yyyyMMdd-NNN).</summary>
public sealed class DocumentSequence
{
    public string Key { get; set; } = "";
    public long LastValue { get; set; }
}
