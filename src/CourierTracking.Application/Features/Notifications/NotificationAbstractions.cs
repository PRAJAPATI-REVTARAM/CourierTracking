using System.ComponentModel.DataAnnotations;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Notifications;

/// <summary>One rendered message ready for a provider.</summary>
public sealed record OutgoingNotification(NotificationChannel Channel, string Recipient, string? Subject, string Body, string Reference);

/// <summary>
/// Outcome of one send attempt. <see cref="Permanent"/> failures (rejected recipient, bad credentials) are not retried;
/// transient ones (timeouts, throttling, server errors) are retried by the dispatcher with growing delays.
/// </summary>
public sealed record NotificationSendResult(bool Succeeded, string? ProviderMessageId, string? Error, bool Permanent)
{
    public static NotificationSendResult Sent(string? id) => new(true, id, null, false);
    public static NotificationSendResult Transient(string error) => new(false, null, error, false);
    public static NotificationSendResult Rejected(string error) => new(false, null, error, true);
}

/// <summary>An email or SMS gateway. Implementations must not throw for delivery failures; they return a result.</summary>
public interface INotificationProvider
{
    NotificationChannel Channel { get; }

    /// <summary>Short name shown to administrators, for example "SMTP" or "Twilio".</summary>
    string Name { get; }

    /// <summary>True for providers that only write to the log. They are refused outside Development.</summary>
    bool IsDevelopmentOnly { get; }

    Task<NotificationSendResult> SendAsync(OutgoingNotification message, CancellationToken ct);
}

/// <summary>The provider configured for each channel, if any.</summary>
public interface INotificationProviderRegistry
{
    INotificationProvider? For(NotificationChannel channel);
}

/// <summary>Configuration section "Notifications".</summary>
public sealed class NotificationOptions
{
    public const string SectionName = "Notifications";

    /// <summary>When false, no messages are queued or sent (the outbox stays empty).</summary>
    public bool Enabled { get; set; } = true;

    /// <summary>Company name used in messages ({{CompanyName}}).</summary>
    [Required, StringLength(120, MinimumLength = 1)]
    public string CompanyName { get; set; } = "CourierX";

    /// <summary>
    /// Public tracking link ({{TrackingUrl}}). Must be absolute https (http only for localhost) and contain
    /// <c>{trackingNumber}</c>, for example <c>https://track.example.com/track/{trackingNumber}</c>.
    /// </summary>
    public string? TrackingUrlTemplate { get; set; }

    /// <summary>Country code added to mobile numbers stored without one, for example "+91". Without it such numbers are skipped.</summary>
    [RegularExpression(@"^\+[1-9][0-9]{0,3}$", ErrorMessage = "Notifications:DefaultCountryCode must look like +91.")]
    public string? DefaultCountryCode { get; set; }

    [Range(2, 300)] public int DispatchIntervalSeconds { get; set; } = 10;
    [Range(1, 200)] public int BatchSize { get; set; } = 25;

    /// <summary>How long a claimed message is reserved for one dispatcher before another may pick it up.</summary>
    [Range(1, 60)] public int LeaseMinutes { get; set; } = 5;

    [Range(5, 1440)] public int DelayCheckIntervalMinutes { get; set; } = 30;

    /// <summary>Only shipments whose expected date passed within this many days get a delay message (older ones were already late before this feature).</summary>
    [Range(1, 30)] public int DelayLookbackDays { get; set; } = 7;

    public static bool IsValidTrackingUrlTemplate(string? template)
    {
        if (string.IsNullOrWhiteSpace(template)) return true;
        if (!template.Contains("{trackingNumber}", StringComparison.Ordinal)) return false;
        if (!Uri.TryCreate(template.Replace("{trackingNumber}", "X", StringComparison.Ordinal), UriKind.Absolute, out var uri)) return false;
        return uri.Scheme == Uri.UriSchemeHttps || (uri.Scheme == Uri.UriSchemeHttp && uri.IsLoopback);
    }
}

public enum EmailProviderKind { None, Smtp, Log }

/// <summary>Configuration section "Notifications:Email". Credentials come from user secrets, environment variables or a vault, never source code.</summary>
public sealed class EmailProviderOptions
{
    public const string SectionName = "Notifications:Email";

    public EmailProviderKind Provider { get; set; } = EmailProviderKind.None;
    public string? Host { get; set; }
    [Range(1, 65535)] public int Port { get; set; } = 587;

    /// <summary>"StartTls" (port 587), "SslOnConnect" (port 465) or "None" (local relay only).</summary>
    public string Security { get; set; } = "StartTls";
    public string? Username { get; set; }
    public string? Password { get; set; }
    public string? FromAddress { get; set; }
    public string? FromName { get; set; }
    [Range(5, 120)] public int TimeoutSeconds { get; set; } = 30;
}

public enum SmsProviderKind { None, Twilio, Log }

/// <summary>Configuration section "Notifications:Sms". The auth token comes from user secrets, environment variables or a vault.</summary>
public sealed class SmsProviderOptions
{
    public const string SectionName = "Notifications:Sms";

    public SmsProviderKind Provider { get; set; } = SmsProviderKind.None;
    public string? AccountSid { get; set; }
    public string? AuthToken { get; set; }

    /// <summary>Sender number in E.164 form. Either this or <see cref="MessagingServiceSid"/> is required for Twilio.</summary>
    public string? From { get; set; }
    public string? MessagingServiceSid { get; set; }
    [Range(5, 120)] public int TimeoutSeconds { get; set; } = 20;
}
