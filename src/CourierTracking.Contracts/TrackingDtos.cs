namespace CourierTracking.Contracts;

/// <summary>
/// Public-safe shipment tracking response returned to anonymous customers.
/// It deliberately contains no sender/receiver names, addresses, phone numbers,
/// signatures, staff identities or operator-entered notes.
/// </summary>
/// <remarks>
/// JSON-compatible superset of the original v1 response: <c>trackingNumber</c>, <c>status</c>,
/// <c>originCity</c>, <c>destinationCity</c>, <c>bookedUtc</c>, <c>deliveredUtc</c> and <c>events</c>
/// keep their names and types; every other member is additive. <c>ServiceType</c> (display text), <c>PackageCount</c> and
/// <c>ExpectedDeliveryDate</c> (business-local calendar date) were added in Phase 5. <c>IsRunningLate</c> (still active
/// after the expected delivery date) was added in Phase 6.
/// </remarks>
public sealed record PublicTrackingDto(
    string TrackingNumber,
    string Status,
    string StatusTitle,
    string StatusHeadline,
    string StatusTone,
    bool IsException,
    bool IsTerminal,
    string OriginCity,
    string DestinationCity,
    DateTime BookedUtc,
    DateTime? DeliveredUtc,
    DateTime LastUpdatedUtc,
    List<PublicTrackingStageDto> Stages,
    List<PublicTrackingEventDto> Events,
    string? ServiceType = null,
    int? PackageCount = null,
    DateOnly? ExpectedDeliveryDate = null,
    bool IsRunningLate = false);

/// <summary>One milestone of the standard delivery journey shown as a progress stepper.</summary>
/// <param name="State">One of <see cref="TrackingStageStates"/>.</param>
public sealed record PublicTrackingStageDto(string Code, string Title, string Icon, string State, DateTime? ReachedUtc);

/// <summary>A recorded tracking event using standardised, customer-facing wording.</summary>
public sealed record PublicTrackingEventDto(
    string Status,
    string Title,
    string Description,
    string? Location,
    DateTime OccurredUtc,
    string Tone,
    string Icon,
    bool IsException,
    bool IsLatest);

/// <summary>Internal (authenticated) event view used by the operations portal. Not returned anonymously.</summary>
public sealed record PublicEventDto(string Status, string Location, string Description, DateTime OccurredUtc);

public static class TrackingStageStates
{
    public const string Completed = "completed";
    public const string Current = "current";
    public const string Pending = "pending";
    public const string Exception = "exception";
    public const string Skipped = "skipped";
}

public static class TrackingTones
{
    public const string Neutral = "neutral";
    public const string Info = "info";
    public const string Success = "success";
    public const string Warning = "warning";
    public const string Danger = "danger";
}

/// <summary>Stable machine-readable codes placed in the <c>code</c> extension of tracking ProblemDetails responses.</summary>
public static class TrackingProblemCodes
{
    public const string InvalidTrackingNumber = "invalid_tracking_number";
    public const string NotFound = "shipment_not_found";
    public const string RateLimited = "rate_limited";
    public const string Unavailable = "tracking_unavailable";
}
