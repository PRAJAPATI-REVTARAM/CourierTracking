namespace CourierTracking.Contracts.Api;

public sealed record NotificationTemplateDto(
    Guid Id, string Event, string EventLabel, string Channel, string Audience, string? Subject, string Body, bool IsActive, DateTime UpdatedUtc, string RowVersion);

public sealed record SaveNotificationTemplateRequest(string? Subject, string Body, bool IsActive, string? RowVersion);

/// <summary><c>Event</c> (optional) picks the sample status shown for <c>{{Status}}</c>.</summary>
public sealed record PreviewTemplateRequest(string Channel, string? Subject, string Body, string? Event = null);

public sealed record PreviewTemplateDto(string? Subject, string Body, int Length, List<string> UnknownPlaceholders);

public sealed record NotificationTemplatesDto(List<NotificationTemplateDto> Templates, List<string> Placeholders, List<NotificationProviderDto> Providers);

/// <summary>A channel's configured provider. Credentials are never returned.</summary>
public sealed record NotificationProviderDto(string Channel, string Provider, bool Configured, bool DevelopmentOnly);

public sealed record NotificationMessageDto(
    Guid Id, Guid ShipmentId, string TrackingNumber, string Event, string EventLabel, string Channel, string Audience, string Recipient,
    string Status, int Attempts, DateTime CreatedUtc, DateTime NextAttemptUtc, DateTime? CompletedUtc, string? LastError, string? Subject,
    string? Body, bool CanRetry, bool CanCancel);

public sealed record NotificationStatusCountsDto(int Pending, int Sent, int Failed, int Skipped, int Cancelled);

public sealed record NotificationMessagesDto(NotificationStatusCountsDto Counts, PagedResult<NotificationMessageDto> Page);

public sealed record NotificationAttemptDto(int Number, bool Succeeded, string? Error, string? ProviderMessageId, int DurationMs, DateTime AttemptedUtc);

public sealed record NotificationOptOutDto(Guid Id, string Channel, string Address, string? Reason, DateTime CreatedUtc);

public sealed record CreateOptOutRequest(string Channel, string Address, string? Reason);
