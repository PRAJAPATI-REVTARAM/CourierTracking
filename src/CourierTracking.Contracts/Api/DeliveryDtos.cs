namespace CourierTracking.Contracts.Api;

// ---------------------------------------------------------------- Shipment operations (Phase 6)

/// <param name="ReasonCode">A <c>PickupFailureReason</c> name, e.g. SenderUnavailable.</param>
public sealed record PickupFailureRequest(string Location, string ReasonCode, string? Note = null);

/// <summary>
/// Failed delivery attempt. Superset of the earlier <c>{ location, description }</c> body: a missing <paramref name="ReasonCode"/>
/// is recorded as Other with the description as note.
/// </summary>
public sealed record DeliveryFailureRequest(string Location, string? Description = null, string? ReasonCode = null, string? Note = null, DateOnly? NextAttemptDate = null);

/// <param name="Type">OnHold, AddressIssue, Damaged or Lost.</param>
/// <param name="Reason">Internal explanation for the team. Never public.</param>
public sealed record HoldRequest(string Type, string Reason, string? Location = null);

public sealed record ResumeRequest(string? Note = null, string? Location = null);

/// <param name="ReasonCode">A <c>ReturnReason</c> name, e.g. RecipientRefused.</param>
public sealed record ReturnRequest(string ReasonCode, string? Note = null, string? Location = null);

public sealed record CompleteReturnRequest(string ReceivedBy, string? Location = null);

/// <summary>Bulk pickup scheduling from the pickup queue.</summary>
public sealed record SchedulePickupsRequest(string PickupStaffId, DateTime ScheduledUtc, List<Guid> ShipmentIds);

/// <summary>Assigns the agent and sends every listed shipment out for delivery in one transaction.</summary>
public sealed record StartRunRequest(string AgentId, List<Guid> ShipmentIds, string Location);

public sealed record StartRunResultDto(int Started, int OtpSent);

public sealed record BulkResultDto(int Updated);

/// <summary>A proof-of-delivery file uploaded for a shipment. Files not used in a delivery are deleted after a while.</summary>
public sealed record PodFileDto(Guid Id, string Kind, string ContentType, long SizeBytes, int Width, int Height, DateTime UploadedUtc, bool Attached);

public static class PodFileKinds
{
    public const string Signature = "Signature";
    public const string Photo = "Photo";
}

// ---------------------------------------------------------------- Shipment details additions

public sealed record ShipmentEventDto(string Status, string Location, string Description, DateTime OccurredUtc, string? RecordedBy, string? BranchCode);

public sealed record DeliveryAttemptDto(int Number, string? AgentName, DateTime StartedUtc, DateTime? CompletedUtc, string Outcome,
    string? FailureReason, string? Note, DateOnly? NextAttemptDate, bool OtpIssued, bool OtpVerified, int OtpSendCount);

public sealed record PickupAttemptDto(int Number, string? StaffName, DateTime AttemptedUtc, string Outcome, string? FailureReason, string? Note);

public sealed record ManifestRefDto(Guid Id, string Number, string Status, string OriginBranchCode, string DestinationBranchCode, string ItemStatus);

/// <summary>Operational state of a shipment for the staff page: custody, exceptions, returns, attempts and proof settings.</summary>
public sealed record ShipmentOperationsDto(
    Guid? HandlingBranchId, string? HandlingBranchName, string? HandlingBranchCode, string? HeldFromStatus,
    string? ReturnReason, DateTime? ReturnInitiatedUtc, DateTime? ReturnedUtc, string? ReturnReceivedBy,
    List<ShipmentEventDto> History, List<DeliveryAttemptDto> DeliveryAttempts, List<PickupAttemptDto> PickupAttempts,
    List<ManifestRefDto> Manifests, int MaxDeliveryAttempts, bool OtpRequired, bool SignatureRequired, bool PhotoRequired,
    int MaxPhotos, int MaxPhotoBytes, int MaxSignatureBytes, List<PodFileDto> PodFiles);

// ---------------------------------------------------------------- Queues and run sheets

public static class OperationQueues
{
    public const string Pickups = "pickups";
    public const string Ready = "ready";
    public const string Out = "out";
    public const string Failed = "failed";
    public const string Exceptions = "exceptions";
    public const string Returns = "returns";

    public static readonly string[] All = [Pickups, Ready, Out, Failed, Exceptions, Returns];
}

public sealed record QueueItemDto(
    Guid Id, string TrackingNumber, string Status, string? HeldFromStatus, string ServiceType,
    string SenderName, string ReceiverName, string ReceiverMobile, string ReceiverAddress, string ReceiverPostalCode,
    string OriginCity, string DestinationCity, int Pieces, string PaymentMode, decimal CodAmount,
    DateOnly? ExpectedDeliveryDate, bool IsDelayed, string? BranchCode, string? HandlingBranchCode,
    string? PickupStaffId, string? PickupStaffName, DateTime? PickupScheduledUtc,
    string? DeliveryAgentId, string? DeliveryAgentName, int DeliveryAttempts, string? LastFailureReason, DateOnly? NextAttemptDate,
    int PickupFailures, string? ManifestNumber, DateTime LastUpdatedUtc);

/// <param name="Counts">Number of shipments in each queue, for the tabs.</param>
public sealed record OperationsQueueDto(string Queue, Dictionary<string, int> Counts, List<QueueItemDto> Items, int TotalCount, int MaxDeliveryAttempts);

public sealed record RunSheetDto(string AgentName, string? BranchCode, string? BranchName, DateOnly Date, DateTime GeneratedUtc, string TimeZone,
    List<RunSheetStopDto> Stops, decimal CodToCollect, int Delivered, int Failed, int Pending);

public sealed record RunSheetStopDto(int Sequence, Guid ShipmentId, string TrackingNumber, string ReceiverName, string? ReceiverCompany,
    string Address, string City, string PostalCode, string Mobile, int Pieces, decimal ChargeableWeightKg, string PaymentMode, decimal CodAmount,
    int AttemptNumber, DateTime StartedUtc, string Outcome, bool OtpRequired, bool IsFragile, string? Instructions);

// ---------------------------------------------------------------- Dispatch manifests

/// <param name="OriginBranchId">Administrators choose the origin; branch managers always dispatch from their own branch.</param>
public sealed record CreateManifestRequest(Guid DestinationBranchId, Guid? OriginBranchId = null, string? VehicleNumber = null, string? DriverName = null, string? Notes = null);

/// <summary>Active branches and hubs a manifest can be sent to: codes and names only, no staff or inventory.</summary>
public sealed record BranchDirectoryDto(Guid Id, string Code, string Name, string Type, string City);

public sealed record ManifestScanRequest(string TrackingNumber);

public sealed record CloseManifestRequest(bool AcceptShortages);

public sealed record ManifestSummaryDto(
    Guid Id, string Number, string Status, Guid OriginBranchId, string OriginBranchCode, string OriginBranchName,
    Guid DestinationBranchId, string DestinationBranchCode, string DestinationBranchName, string DestinationBranchType,
    string? VehicleNumber, string? DriverName, int Items, int Received, int Missing,
    DateTime CreatedUtc, DateTime? DispatchedUtc, DateTime? ClosedUtc, string? CreatedBy);

public sealed record ManifestItemDto(Guid ShipmentId, string TrackingNumber, string ShipmentStatus, string ItemStatus, string OriginCity, string DestinationCity,
    int Pieces, decimal ChargeableWeightKg, string PaymentMode, decimal CodAmount, DateTime LoadedUtc, DateTime? ReceivedUtc, bool IsReturn);

/// <param name="CanLoad">Caller may add/remove shipments, dispatch or cancel (origin side, manifest open).</param>
/// <param name="CanReceive">Caller may receive shipments or close the manifest (destination side, manifest dispatched).</param>
public sealed record ManifestDetailsDto(ManifestSummaryDto Manifest, string? Notes, List<ManifestItemDto> Items, bool CanLoad, bool CanReceive,
    string? DispatchedBy, string? ClosedBy);

public sealed record ManifestCandidateDto(Guid ShipmentId, string TrackingNumber, string Status, string DestinationCity, int Pieces,
    decimal ChargeableWeightKg, bool IsReturn, string ServiceType, DateTime LastUpdatedUtc);

public sealed record ManifestScanResultDto(ManifestItemDto Item, bool ManifestClosed);
