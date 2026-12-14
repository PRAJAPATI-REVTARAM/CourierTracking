using System.Text;
using System.Text.RegularExpressions;

namespace CourierTracking.Domain;

public enum NotificationChannel { Email, Sms }

public enum NotificationAudience { Sender, Receiver }

/// <summary>Customer-facing moments that can trigger a message.</summary>
public enum NotificationEvent { ShipmentBooked, PickedUp, Dispatched, ArrivedAtDestination, OutForDelivery, Delivered, DeliveryFailed, Delayed, ReturnInitiated }

public enum NotificationStatus { Pending, Sent, Failed, Skipped, Cancelled }

public static class NotificationEvents
{
    /// <summary>The event a recorded shipment status raises, if any. Exceptions (holds) and internal scans raise none.</summary>
    public static NotificationEvent? ForStatus(ShipmentStatus status) => status switch
    {
        ShipmentStatus.Booked => NotificationEvent.ShipmentBooked,
        ShipmentStatus.PickedUp => NotificationEvent.PickedUp,
        ShipmentStatus.InTransit => NotificationEvent.Dispatched,
        ShipmentStatus.ArrivedAtDestination => NotificationEvent.ArrivedAtDestination,
        ShipmentStatus.OutForDelivery => NotificationEvent.OutForDelivery,
        ShipmentStatus.Delivered => NotificationEvent.Delivered,
        ShipmentStatus.DeliveryFailed => NotificationEvent.DeliveryFailed,
        ShipmentStatus.ReturnInitiated => NotificationEvent.ReturnInitiated,
        _ => null,
    };

    /// <summary>Events sent at most once per shipment, channel and audience (hub scans repeat "in transit", for example).</summary>
    public static bool OncePerShipment(NotificationEvent e) => e is not (NotificationEvent.OutForDelivery or NotificationEvent.DeliveryFailed);

    public static string Describe(NotificationEvent e) => e switch
    {
        NotificationEvent.ShipmentBooked => "Shipment booked",
        NotificationEvent.PickedUp => "Picked up",
        NotificationEvent.Dispatched => "Dispatched / in transit",
        NotificationEvent.ArrivedAtDestination => "Arrived at destination branch",
        NotificationEvent.OutForDelivery => "Out for delivery",
        NotificationEvent.Delivered => "Delivered",
        NotificationEvent.DeliveryFailed => "Delivery attempt failed",
        NotificationEvent.Delayed => "Running late",
        NotificationEvent.ReturnInitiated => "Return to sender started",
        _ => e.ToString(),
    };
}

/// <summary>
/// Safe text templates: only the placeholders listed in <see cref="Placeholders"/> are allowed, values are inserted as
/// plain text (email is sent as a plain-text part, never HTML), and nothing in a template can run code.
/// Customer messages carry only public-safe values: no addresses, phone numbers, internal reasons or staff notes.
/// </summary>
public static partial class NotificationTemplateText
{
    public const int MaxSubjectLength = 200;
    public const int MaxEmailBodyLength = 4000;
    public const int MaxSmsBodyLength = 480;

    public static readonly IReadOnlyList<string> Placeholders =
        ["TrackingNumber", "RecipientName", "SenderName", "ReceiverName", "OriginCity", "DestinationCity", "Status", "ExpectedDeliveryDate", "TrackingUrl", "CompanyName"];

    /// <summary>Placeholders used in the text that are not on the allowed list.</summary>
    public static IReadOnlyList<string> UnknownPlaceholders(string? text) =>
        PlaceholderPattern().Matches(text ?? "").Select(m => m.Groups[1].Value)
            .Where(p => !Placeholders.Contains(p, StringComparer.Ordinal)).Distinct().ToList();

    public static string Render(string template, IReadOnlyDictionary<string, string> values)
    {
        var sb = new StringBuilder(template.Length + 64);
        var last = 0;
        foreach (Match m in PlaceholderPattern().Matches(template))
        {
            sb.Append(template, last, m.Index - last);
            sb.Append(values.TryGetValue(m.Groups[1].Value, out var v) ? v : "");
            last = m.Index + m.Length;
        }
        sb.Append(template, last, template.Length - last);
        return sb.ToString();
    }

    [GeneratedRegex(@"\{\{\s*([A-Za-z]+)\s*\}\}")]
    private static partial Regex PlaceholderPattern();
}

/// <summary>The message text for one event, channel and audience. Editable by administrators; inactive templates send nothing.</summary>
public sealed class NotificationTemplate
{
    private NotificationTemplate() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public NotificationEvent Event { get; private set; }
    public NotificationChannel Channel { get; private set; }
    public NotificationAudience Audience { get; private set; }
    public string? Subject { get; private set; }
    public string Body { get; private set; } = "";
    public bool IsActive { get; private set; }
    public DateTime UpdatedUtc { get; private set; } = DateTime.UtcNow;
    public string? UpdatedByUserId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public static NotificationTemplate Create(NotificationEvent e, NotificationChannel channel, NotificationAudience audience,
        string? subject, string body, bool isActive, string? userId)
    {
        var t = new NotificationTemplate { Event = e, Channel = channel, Audience = audience };
        t.Update(subject, body, isActive, userId);
        return t;
    }

    public void Update(string? subject, string body, bool isActive, string? userId)
    {
        body = body?.Trim() ?? "";
        if (body.Length == 0) throw new DomainValidationException("The message text is required.");
        var max = Channel == NotificationChannel.Sms ? NotificationTemplateText.MaxSmsBodyLength : NotificationTemplateText.MaxEmailBodyLength;
        if (body.Length > max) throw new DomainValidationException($"The message text cannot exceed {max} characters.");
        string? subj = null;
        if (Channel == NotificationChannel.Email)
        {
            subj = subject?.Trim();
            if (string.IsNullOrEmpty(subj)) throw new DomainValidationException("An email subject is required.");
            if (subj.Length > NotificationTemplateText.MaxSubjectLength) throw new DomainValidationException($"The subject cannot exceed {NotificationTemplateText.MaxSubjectLength} characters.");
            if (subj.Contains('\r') || subj.Contains('\n')) throw new DomainValidationException("The subject must be a single line.");
        }
        var unknown = NotificationTemplateText.UnknownPlaceholders(body).Concat(NotificationTemplateText.UnknownPlaceholders(subj)).Distinct().ToList();
        if (unknown.Count > 0) throw new DomainValidationException($"Unknown placeholder: {string.Join(", ", unknown.Select(u => "{{" + u + "}}"))}.");
        Subject = subj;
        Body = body;
        IsActive = isActive;
        UpdatedUtc = DateTime.UtcNow;
        UpdatedByUserId = userId;
    }
}

/// <summary>
/// One message to one recipient (the transactional outbox). Written in the same transaction as the shipment change that
/// caused it, then sent by a background worker, so a provider outage never fails or rolls back the shipment operation.
/// </summary>
public sealed class NotificationMessage
{
    public const int MaxAttempts = 5;
    public const int MaxErrorLength = 500;
    private static readonly TimeSpan[] Backoff = [TimeSpan.FromMinutes(1), TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(15), TimeSpan.FromHours(1)];

    private NotificationMessage() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShipmentId { get; private set; }
    public string TrackingNumber { get; private set; } = "";
    public NotificationEvent Event { get; private set; }
    public NotificationChannel Channel { get; private set; }
    public NotificationAudience Audience { get; private set; }
    /// <summary>Email address or mobile number captured when the message was queued.</summary>
    public string Recipient { get; private set; } = "";
    public NotificationStatus Status { get; private set; } = NotificationStatus.Pending;
    public int Attempts { get; private set; }
    public DateTime CreatedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime NextAttemptUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? LockedUntilUtc { get; private set; }
    public Guid? LockToken { get; private set; }
    public string? Subject { get; private set; }
    public string? Body { get; private set; }
    public string? LastError { get; private set; }
    public string? ProviderMessageId { get; private set; }
    public DateTime? CompletedUtc { get; private set; }

    public static NotificationMessage Queue(Guid shipmentId, string trackingNumber, NotificationEvent e, NotificationChannel channel,
        NotificationAudience audience, string recipient, DateTime nowUtc) => new()
    {
        ShipmentId = shipmentId, TrackingNumber = trackingNumber, Event = e, Channel = channel, Audience = audience,
        Recipient = recipient.Trim(), CreatedUtc = nowUtc, NextAttemptUtc = nowUtc,
    };

    public void Rendered(string? subject, string body)
    {
        Subject = subject;
        Body = body;
    }

    public void MarkSent(string? providerMessageId, DateTime nowUtc)
    {
        Attempts++;
        Status = NotificationStatus.Sent;
        ProviderMessageId = providerMessageId?.Length > 100 ? providerMessageId[..100] : providerMessageId;
        LastError = null;
        CompletedUtc = nowUtc;
        Release();
    }

    /// <summary>Records a failed attempt. Transient errors are retried with growing delays; permanent ones fail at once.</summary>
    public void MarkAttemptFailed(string error, bool permanent, DateTime nowUtc)
    {
        Attempts++;
        LastError = Trim(error);
        if (permanent || Attempts >= MaxAttempts)
        {
            Status = NotificationStatus.Failed;
            CompletedUtc = nowUtc;
        }
        else NextAttemptUtc = nowUtc + Backoff[Math.Min(Attempts - 1, Backoff.Length - 1)];
        Release();
    }

    /// <summary>Not sent on purpose (opt-out, no provider, invalid address). Never retried automatically.</summary>
    public void Skip(string reason, DateTime nowUtc)
    {
        Status = NotificationStatus.Skipped;
        LastError = Trim(reason);
        CompletedUtc = nowUtc;
        Release();
    }

    /// <summary>Puts a failed or skipped message back in the queue (administrator action).</summary>
    public void Retry(DateTime nowUtc)
    {
        if (Status is not (NotificationStatus.Failed or NotificationStatus.Skipped)) throw new BusinessRuleException("Only failed or skipped messages can be sent again.");
        Status = NotificationStatus.Pending;
        Attempts = 0;
        NextAttemptUtc = nowUtc;
        CompletedUtc = null;
        LastError = null;
        Release();
    }

    public void Cancel(DateTime nowUtc)
    {
        if (Status != NotificationStatus.Pending) throw new BusinessRuleException("Only messages waiting to be sent can be cancelled.");
        Status = NotificationStatus.Cancelled;
        CompletedUtc = nowUtc;
        Release();
    }

    private void Release()
    {
        LockToken = null;
        LockedUntilUtc = null;
    }

    private static string Trim(string value) => value.Length > MaxErrorLength ? value[..MaxErrorLength] : value;
}

/// <summary>One send attempt, kept for the notification log.</summary>
public sealed class NotificationAttempt
{
    private NotificationAttempt() { }

    public NotificationAttempt(Guid messageId, int number, bool succeeded, string? error, string? providerMessageId, int durationMs, DateTime attemptedUtc)
    {
        MessageId = messageId;
        Number = number;
        Succeeded = succeeded;
        Error = error?.Length > NotificationMessage.MaxErrorLength ? error[..NotificationMessage.MaxErrorLength] : error;
        ProviderMessageId = providerMessageId?.Length > 100 ? providerMessageId[..100] : providerMessageId;
        DurationMs = durationMs;
        AttemptedUtc = attemptedUtc;
    }

    public long Id { get; private set; }
    public Guid MessageId { get; private set; }
    public int Number { get; private set; }
    public bool Succeeded { get; private set; }
    public string? Error { get; private set; }
    public string? ProviderMessageId { get; private set; }
    public int DurationMs { get; private set; }
    public DateTime AttemptedUtc { get; private set; }
}

/// <summary>A contact who asked not to receive messages on a channel (for example after replying STOP).</summary>
public sealed partial class NotificationOptOut
{
    private NotificationOptOut() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public NotificationChannel Channel { get; private set; }
    /// <summary>Normalised address: lower-case email, or digits-only mobile with its leading '+'.</summary>
    public string Address { get; private set; } = "";
    public string? Reason { get; private set; }
    public DateTime CreatedUtc { get; private set; } = DateTime.UtcNow;
    public string? CreatedByUserId { get; private set; }

    public static NotificationOptOut Create(NotificationChannel channel, string address, string? reason, string? userId, string? defaultCountryCode = null)
    {
        var normalized = Normalize(channel, address, defaultCountryCode) ?? throw new DomainValidationException(channel == NotificationChannel.Email
            ? "Enter a valid email address." : "Enter the mobile number with its country code, for example +91 98765 43210.");
        if (reason?.Trim().Length > 200) throw new DomainValidationException("The reason cannot exceed 200 characters.");
        return new NotificationOptOut { Channel = channel, Address = normalized, Reason = string.IsNullOrWhiteSpace(reason) ? null : reason.Trim(), CreatedByUserId = userId };
    }

    /// <summary>Canonical form used for matching opt-outs, or null if the address is not usable for the channel.</summary>
    public static string? Normalize(NotificationChannel channel, string? address, string? defaultCountryCode = null)
    {
        if (string.IsNullOrWhiteSpace(address)) return null;
        var a = address.Trim();
        if (channel == NotificationChannel.Email)
            return EmailPattern().IsMatch(a) && a.Length <= 254 ? a.ToLowerInvariant() : null;
        var digits = new string(a.Where(char.IsDigit).ToArray());
        if (a.StartsWith('+')) return digits.Length is >= 8 and <= 15 ? "+" + digits : null;
        if (a.StartsWith("00", StringComparison.Ordinal)) return digits.Length is >= 10 and <= 17 ? "+" + digits[2..] : null;
        if (defaultCountryCode is { Length: > 1 } cc && cc.StartsWith('+') && digits.Length is >= 6 and <= 12)
            return cc + digits.TrimStart('0');
        return null;
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();
}
