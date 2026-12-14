using CourierTracking.Application.Features.Deliveries;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Delivery;

/// <summary>
/// Development stand-in for an SMS/email provider: writes the delivery code to the application log so OTP delivery
/// can be tried end to end. Codes in logs are secrets, so this sender is refused outside Development
/// (see <see cref="DeliveryOperationsRegistration"/>). Real providers arrive with the notification module (Phase 7).
/// </summary>
public sealed class LoggingDeliveryOtpSender(ILogger<LoggingDeliveryOtpSender> log) : IDeliveryOtpSender
{
    public bool IsDevelopmentOnly => true;

    public Task SendAsync(DeliveryOtpMessage message, CancellationToken ct)
    {
        log.LogWarning("DEVELOPMENT ONLY - delivery code for {TrackingNumber} is {Code} (valid until {ExpiresUtc:u}). Configure an SMS/email sender before production.",
            message.TrackingNumber, message.Code, message.ExpiresUtc);
        return Task.CompletedTask;
    }
}
