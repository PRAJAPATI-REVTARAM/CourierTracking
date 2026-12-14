namespace CourierTracking.Contracts.Api;

// ---------------------------------------------------------------- Shipments

/// <summary>Row of the operations shipment table. Members after <c>BookedUtc</c> were added in Phase 5 and are optional for older callers.</summary>
public sealed record ShipmentListItemDto(
    Guid Id, string TrackingNumber, string SenderName, string ReceiverName, string OriginCity, string DestinationCity, string Status, DateTime BookedUtc,
    string ServiceType = "Standard", DateOnly? ExpectedDeliveryDate = null, string? BranchCode = null,
    string? PickupStaffName = null, string? DeliveryAgentName = null, bool IsDelayed = false);

public sealed record ContactDto(string Name, string? Company, string Mobile, string? Email, string AddressLine1, string? AddressLine2, string PostalCode);

public sealed record PackageDto(string PackageType, string? Description, int Count, decimal ActualWeightKg,
    decimal? LengthCm, decimal? WidthCm, decimal? HeightCm, decimal DeclaredValue, bool IsFragile, string? SpecialInstructions);

/// <summary>Package as stored, including the weights calculated by the server.</summary>
public sealed record PackageDetailsDto(string PackageType, string? Description, int Count, decimal ActualWeightKg,
    decimal? LengthCm, decimal? WidthCm, decimal? HeightCm, decimal VolumetricWeightKg, decimal ChargeableWeightKg,
    decimal DeclaredValue, bool IsFragile, string? SpecialInstructions);

/// <summary>Create or edit a shipment. On edit, <see cref="RowVersion"/> must be the value last read, so concurrent edits are detected.</summary>
public sealed record ShipmentFormRequest(
    string ShipmentType, string ServiceType, string TransportMode, string? ReferenceNumber, DateOnly? ExpectedDeliveryDate,
    Guid? BranchId, Guid OriginCityId, Guid DestinationCityId,
    ContactDto Sender, ContactDto Receiver, PackageDto Package,
    string PaymentMode, decimal CodAmount, string? RowVersion = null,
    // Phase 11: the customer account. On create, null means none. On edit, null keeps the current link and Guid.Empty removes it,
    // so clients written before customers existed never unlink a customer by accident.
    Guid? CustomerId = null);

public sealed record CancelShipmentRequest(string Reason, string? RowVersion = null);

public sealed record ShipmentDetailsDto(
    Guid Id, string TrackingNumber, string SenderName, string ReceiverName, string OriginCity, string DestinationCity, string Status,
    DateTime BookedUtc, DateTime? DeliveredUtc, Guid? BranchId, List<PublicEventDto> Events, ShipmentAssignmentDto? Assignment, ProofOfDeliveryDto? ProofOfDelivery,
    string? BranchName, string ShipmentType, string ServiceType, string TransportMode, string? ReferenceNumber, DateOnly? ExpectedDeliveryDate,
    Guid? OriginCityId, Guid? DestinationCityId, ContactDto Sender, ContactDto Receiver, PackageDetailsDto Package,
    string PaymentMode, decimal CodAmount, DateTime? UpdatedUtc, DateTime? CancelledUtc, string? CancellationReason, string RowVersion,
    bool IsDelayed, bool CanEdit, bool CanEditRoute, bool CanCancel, ShipmentOperationsDto? Operations = null, CustomerSummaryDto? Customer = null);

public sealed record ShipmentAssignmentDto(string? PickupStaffId,string? PickupStaffName,string? DeliveryAgentId,string? DeliveryAgentName,DateTime? PickupScheduledUtc,DateTime? PickedUpUtc,DateTime? DispatchedUtc,DateTime? OutForDeliveryUtc);
/// <summary>Proof of delivery. Members after <c>ReceivedUtc</c> were added in Phase 6.</summary>
public sealed record ProofOfDeliveryDto(string RecipientName,string? DeliveryNotes,string? ProofStorageKey,DateTime ReceivedUtc,
    string? Relationship = null, bool OtpVerified = false, decimal? CodCollected = null, string? RecordedBy = null);
public sealed record AssignShipmentRequest(string? PickupStaffId,string? DeliveryAgentId,DateTime? PickupScheduledUtc);
public sealed record UpdateShipmentBranchRequest(Guid? BranchId);
public sealed record ShipmentTransitionRequest(string Location,string Description);
/// <summary>
/// Confirms delivery. Superset of the earlier body. <paramref name="SignatureFileId"/> and <paramref name="PhotoFileIds"/> refer to
/// files uploaded first to <c>POST /shipments/{id}/pod-files</c>. <paramref name="ProofStorageKey"/> is the legacy free-text key, kept for older clients.
/// </summary>
public sealed record PodRequest(string RecipientName, string? Notes, string? ProofStorageKey,
    string? Relationship = null, string? Otp = null, Guid? SignatureFileId = null, List<Guid>? PhotoFileIds = null, decimal? CodCollected = null);
public sealed record PagedShipmentsDto(int TotalCount,int Page,int PageSize,List<ShipmentListItemDto> Items);

/// <summary>Filters for the shipment table and CSV export. Dates are business-local calendar dates (yyyy-MM-dd).</summary>
public sealed record ShipmentListQuery
{
    public string? Search { get; init; }
    public string? Status { get; init; }
    public Guid? BranchId { get; init; }
    public string? ServiceType { get; init; }
    public string? From { get; init; }
    public string? To { get; init; }
    public bool? Delayed { get; init; }
    public string? Sort { get; init; }
    public bool? Descending { get; init; }
    /// <summary>Only bookings of this customer account.</summary>
    public Guid? CustomerId { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = 20;
}

public static class ShipmentSortFields
{
    public const string BookedUtc = "booked";
    public const string TrackingNumber = "tracking";
    public const string Sender = "sender";
    public const string Receiver = "receiver";
    public const string Origin = "origin";
    public const string Destination = "destination";
    public const string ServiceType = "service";
    public const string Status = "status";
    public const string ExpectedDelivery = "expected";
}

// ---------------------------------------------------------------- Dashboard

/// <param name="Period">today, yesterday, last7, last30 or custom.</param>
public sealed record DashboardDto(
    string Period, string PeriodLabel, DateOnly From, DateOnly To, string? BranchName, DateTime GeneratedUtc, string TimeZone,
    DashboardKpisDto Kpis, List<DailyTrendDto> Daily, List<StatusCountDto> Statuses, List<BranchPerformanceDto> Branches,
    List<CityCountDto> TopDestinations, List<ShipmentListItemDto> Recent, List<ShipmentListItemDto> DelayedAlerts);

/// <summary>
/// Period figures: <c>Bookings</c>, <c>Delivered</c>, <c>Returned</c>, <c>FailedDeliveryAttempts</c>, <c>Cancelled</c>, rates and averages.
/// Snapshot figures (now): <c>TotalShipments</c>, <c>PendingPickup</c>, <c>InTransit</c>, <c>OutForDelivery</c>, <c>Delayed</c>,
/// <c>ActiveBranches</c>, <c>CodInPipeline</c>.
/// </summary>
public sealed record DashboardKpisDto(
    int TotalShipments, int Bookings, int PendingPickup, int InTransit, int OutForDelivery, int Delivered, int Delayed,
    int Returned, int FailedDeliveryAttempts, int Cancelled, int ActiveBranches, decimal CodInPipeline,
    double? DeliveryAttemptSuccessRate, double? AverageDeliveryHours, double? SlaCompliance, int SlaMeasured,
    int Exceptions = 0, int ReturnsInProgress = 0);

public sealed record DailyTrendDto(DateOnly Date, int Booked, int Delivered);
public sealed record StatusCountDto(string Status, int Count);
public sealed record CityCountDto(string City, int Count);
public sealed record BranchPerformanceDto(Guid? BranchId, string BranchCode, string BranchName, int Booked, int Delivered, int Active, int Delayed, double? DeliveredOnTimeRate);

// ---------------------------------------------------------------- Branches

public sealed record BranchDto(
    Guid Id, string Code, string Name, string City, string Address, bool IsActive, int StaffCount,
    string Type = "Branch", Guid? CityId = null, string? PostalCode = null, string? ContactNumber = null, string? OperatingHours = null,
    int ActiveShipments = 0, List<string>? Managers = null);

public sealed record CreateBranchRequest(string Code, string Name, Guid CityId, string Address,
    string Type = "Branch", string? PostalCode = null, string? ContactNumber = null, string? OperatingHours = null);

/// <summary>The branch code is permanent once created, because it appears on labels and in references.</summary>
public sealed record UpdateBranchRequest(string Name, string Type, Guid CityId, string Address, string? PostalCode, string? ContactNumber, string? OperatingHours);

public sealed record BranchDetailsDto(BranchDto Branch, List<StaffDto> Staff, List<StatusCountDto> Inventory, BranchPerformanceDto Last30Days, double? AverageDeliveryHours30Days);

// ---------------------------------------------------------------- Locations

public sealed record CountryDto(Guid Id,string Name,string Iso2Code);
public sealed record StateDto(Guid Id,Guid CountryId,string Name,string Code);
public sealed record CityDto(Guid Id,Guid StateId,Guid CountryId,string Name,string? PostalCode,bool IsActive,string StateName,string CountryName);
public sealed record CreateCityRequest(Guid StateId,string Name,string? PostalCode);

// ---------------------------------------------------------------- Staff

public sealed record StaffDto(string Id, string DisplayName, string Email, string? BranchName, string[] Roles, bool IsLocked,
    Guid? BranchId = null, string? BranchCode = null, int ActiveAssignments = 0, bool MfaEnabled = false);

public sealed record CreateStaffRequest(string Name,string Email,string Password,string Role,Guid BranchId);
public sealed record UpdateStaffRequest(string Name, string Role, Guid BranchId);
public sealed record SetStaffLockRequest(bool Locked);
public sealed record ResetStaffPasswordRequest(string NewPassword);

public static class StaffRoles
{
    public const string Admin = "Admin";
    public const string BranchManager = "BranchManager";
    public const string Staff = "Staff";
    public const string DeliveryAgent = "DeliveryAgent";

    /// <summary>Roles that can be granted from staff management. Administrator accounts are provisioned separately.</summary>
    public static readonly string[] Assignable = [BranchManager, Staff, DeliveryAgent];
}

// ---------------------------------------------------------------- Dashboard trends (Phase 8)

/// <summary>Calendar months in the business time zone, oldest first; the last month is the current, partial one.</summary>
public sealed record MonthlyTrendsDto(string TimeZone, string? BranchName, DateTime GeneratedUtc, List<MonthlyTrendDto> Months);

/// <param name="DeliverySuccessRate">Delivered ÷ delivery attempts (delivered + failed) recorded in the month; null when there were none.</param>
/// <param name="SlaCompliance">Share of the month's deliveries made on or before their expected date; null when none had one.</param>
/// <param name="Collected">Payments received less refunds, by date received.</param>
public sealed record MonthlyTrendDto(int Year, int Month, int Booked, int Delivered, int DeliveryAttempts, double? DeliverySuccessRate,
    int SlaMeasured, double? SlaCompliance, decimal Invoiced, decimal Collected);

/// <summary>Work that needs attention, counted for the signed-in user's scope. Only alerts with something to do are listed.</summary>
public sealed record AlertsDto(DateTime GeneratedUtc, List<AlertDto> Items);

/// <param name="Key">One of <see cref="AlertKeys"/>.</param>
/// <param name="Severity">critical, warning or info.</param>
/// <param name="OldestUtc">When the oldest item in the alert started waiting, where that is known.</param>
public sealed record AlertDto(string Key, string Severity, int Count, DateTime? OldestUtc);

public static class AlertKeys
{
    public const string Exceptions = "exceptions";
    public const string FailedNotifications = "failed-notifications";
    public const string Delayed = "delayed";
    public const string FailedDeliveries = "failed-deliveries";
    public const string FailedPickups = "failed-pickups";
    public const string UnscheduledPickups = "unscheduled-pickups";
    public const string MyPickups = "my-pickups";
    public const string MyDeliveries = "my-deliveries";
    public const string InboundManifests = "inbound-manifests";
    public const string CodNotDeposited = "cod-not-deposited";
    public const string OverdueInvoices = "overdue-invoices";
}

/// <summary>The signed-in user's display preferences.</summary>
public sealed record UserPreferencesDto(string Theme);
public sealed record UpdatePreferencesRequest(string Theme);

/// <summary>Portal colour schemes. System follows the device's light or dark setting.</summary>
public static class ThemePreferences
{
    public const string Light = "light";
    public const string Dark = "dark";
    public const string System = "system";
    public static readonly string[] All = [Light, Dark, System];
    public static bool IsValid(string? value) => value is Light or Dark or System;
}
