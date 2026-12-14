using System.ComponentModel.DataAnnotations;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Deliveries;

public enum OtpMode { Disabled, CodOnly, All }

/// <summary>Delivery rules (section "Delivery"). Validated at startup.</summary>
public sealed class DeliveryOptions
{
    public const string SectionName = "Delivery";

    /// <summary>Failed attempts allowed before the shipment must be returned to origin.</summary>
    [Range(1, 10)] public int MaxDeliveryAttempts { get; set; } = 3;

    /// <summary>Proof of delivery must include the recipient's signature.</summary>
    public bool RequireSignature { get; set; }

    /// <summary>Proof of delivery must include at least one photo.</summary>
    public bool RequirePhoto { get; set; }

    /// <summary>When the recipient must give a one-time delivery code. Needs an OTP sender (SMS/email, Phase 7) outside Development.</summary>
    public OtpMode OtpMode { get; set; } = OtpMode.Disabled;

    [Range(1, 72)] public int OtpValidityHours { get; set; } = 24;
    [Range(3, 10)] public int OtpMaxChecks { get; set; } = 5;

    [Range(1, 10)] public int MaxPhotosPerDelivery { get; set; } = 3;
    [Range(100 * 1024, 20 * 1024 * 1024)] public int MaxPhotoBytes { get; set; } = 5 * 1024 * 1024;
    [Range(10 * 1024, 2 * 1024 * 1024)] public int MaxSignatureBytes { get; set; } = 512 * 1024;

    /// <summary>Uploaded proof files not used in a delivery within this time are deleted.</summary>
    [Range(1, 168)] public int StagedFileRetentionHours { get; set; } = 24;

    public bool OtpRequiredFor(PaymentMode mode) => OtpMode == OtpMode.All || (OtpMode == OtpMode.CodOnly && mode == PaymentMode.CashOnDelivery);
}

/// <summary>Delivery code to send to the recipient.</summary>
public sealed record DeliveryOtpMessage(string TrackingNumber, string ReceiverName, string ReceiverMobile, string? ReceiverEmail, string Code, DateTime ExpiresUtc);

/// <summary>Sends delivery codes to recipients. SMS and email providers arrive with the notification module (Phase 7).</summary>
public interface IDeliveryOtpSender
{
    /// <summary>True for senders that only log the code; these are refused outside Development.</summary>
    bool IsDevelopmentOnly { get; }

    Task SendAsync(DeliveryOtpMessage message, CancellationToken ct);
}
