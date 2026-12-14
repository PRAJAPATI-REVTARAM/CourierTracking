using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Billing;

public sealed class NotificationTests
{
    [Fact]
    public void Templates_render_only_known_placeholders_as_plain_values()
    {
        var text = NotificationTemplateText.Render("Hi {{RecipientName}}, {{ TrackingNumber }} is {{Status}}.{{Unknown}}",
            new Dictionary<string, string> { ["RecipientName"] = "Asha", ["TrackingNumber"] = "CRX2026000001", ["Status"] = "out for delivery" });
        Assert.Equal("Hi Asha, CRX2026000001 is out for delivery.", text);
        Assert.Equal(["Unknown"], NotificationTemplateText.UnknownPlaceholders("{{TrackingNumber}} {{Unknown}}"));
    }

    [Fact]
    public void Templates_refuse_unknown_placeholders_overlong_sms_and_multi_line_subjects()
    {
        Assert.Throws<DomainValidationException>(() => NotificationTemplate.Create(NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Sender,
            null, "Delivered to {{ReceiverAddress}}", true, null));
        Assert.Throws<DomainValidationException>(() => NotificationTemplate.Create(NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Sender,
            null, new string('x', NotificationTemplateText.MaxSmsBodyLength + 1), true, null));
        Assert.Throws<DomainValidationException>(() => NotificationTemplate.Create(NotificationEvent.Delivered, NotificationChannel.Email, NotificationAudience.Sender,
            "Line one\nBcc: someone@example.com", "Body", true, null));
        Assert.Throws<DomainValidationException>(() => NotificationTemplate.Create(NotificationEvent.Delivered, NotificationChannel.Email, NotificationAudience.Sender,
            null, "Body", true, null));
        var sms = NotificationTemplate.Create(NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Sender, "ignored", "{{TrackingNumber}} delivered", true, null);
        Assert.Null(sms.Subject);
    }

    [Theory]
    [InlineData(ShipmentStatus.Booked, NotificationEvent.ShipmentBooked)]
    [InlineData(ShipmentStatus.InTransit, NotificationEvent.Dispatched)]
    [InlineData(ShipmentStatus.OutForDelivery, NotificationEvent.OutForDelivery)]
    [InlineData(ShipmentStatus.ReturnInitiated, NotificationEvent.ReturnInitiated)]
    public void Statuses_map_to_customer_events(ShipmentStatus status, NotificationEvent expected) =>
        Assert.Equal(expected, NotificationEvents.ForStatus(status));

    [Theory]
    [InlineData(ShipmentStatus.Lost)]
    [InlineData(ShipmentStatus.AddressIssue)]
    [InlineData(ShipmentStatus.ReceivedAtOrigin)]
    [InlineData(ShipmentStatus.Cancelled)]
    public void Exceptions_and_internal_scans_send_nothing(ShipmentStatus status) => Assert.Null(NotificationEvents.ForStatus(status));

    [Fact]
    public void Transient_failures_back_off_and_give_up_after_the_maximum()
    {
        var now = new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc);
        var m = NotificationMessage.Queue(Guid.NewGuid(), "CRX2026000001", NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Sender, "+919810012345", now);
        m.MarkAttemptFailed("timeout", permanent: false, now);
        Assert.Equal(NotificationStatus.Pending, m.Status);
        Assert.Equal(now.AddMinutes(1), m.NextAttemptUtc);
        m.MarkAttemptFailed("timeout", false, now);
        Assert.Equal(now.AddMinutes(5), m.NextAttemptUtc);
        for (var i = 2; i < NotificationMessage.MaxAttempts; i++) m.MarkAttemptFailed("timeout", false, now);
        Assert.Equal(NotificationStatus.Failed, m.Status);
        m.Retry(now);
        Assert.Equal(NotificationStatus.Pending, m.Status);
        Assert.Equal(0, m.Attempts);
    }

    [Fact]
    public void Permanent_failures_fail_at_once_and_only_pending_messages_can_be_cancelled()
    {
        var now = DateTime.UtcNow;
        var m = NotificationMessage.Queue(Guid.NewGuid(), "CRX2026000001", NotificationEvent.Delivered, NotificationChannel.Email, NotificationAudience.Sender, "a@example.com", now);
        m.MarkAttemptFailed("mailbox does not exist", permanent: true, now);
        Assert.Equal(NotificationStatus.Failed, m.Status);
        Assert.Throws<BusinessRuleException>(() => m.Cancel(now));
    }

    [Theory]
    [InlineData(NotificationChannel.Sms, "+91 98100 12345", null, "+919810012345")]
    [InlineData(NotificationChannel.Sms, "0091-98100-12345", null, "+919810012345")]
    [InlineData(NotificationChannel.Sms, "98100 12345", "+91", "+919810012345")]
    [InlineData(NotificationChannel.Sms, "98100 12345", null, null)]
    [InlineData(NotificationChannel.Email, " Asha@Example.COM ", null, "asha@example.com")]
    [InlineData(NotificationChannel.Email, "not-an-email", null, null)]
    public void Addresses_are_normalised_for_matching_and_sending(NotificationChannel channel, string input, string? countryCode, string? expected) =>
        Assert.Equal(expected, NotificationOptOut.Normalize(channel, input, countryCode));
}
