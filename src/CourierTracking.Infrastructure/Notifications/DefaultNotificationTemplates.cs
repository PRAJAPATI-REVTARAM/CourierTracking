using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Notifications;

/// <summary>
/// The starting set of templates: every event, channel and audience, with the common ones switched on. Used to seed new
/// databases; upgrade script 09 inserts the same rows. Administrators edit them under Settings, Notifications. Templates use
/// public-safe values only (no addresses, phone numbers or internal notes).
/// </summary>
public static class DefaultNotificationTemplates
{
    private static readonly HashSet<(NotificationEvent, NotificationChannel, NotificationAudience)> ActiveByDefault =
    [
        (NotificationEvent.ShipmentBooked, NotificationChannel.Sms, NotificationAudience.Receiver),
        (NotificationEvent.OutForDelivery, NotificationChannel.Sms, NotificationAudience.Receiver),
        (NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Receiver),
        (NotificationEvent.DeliveryFailed, NotificationChannel.Sms, NotificationAudience.Receiver),
        (NotificationEvent.Delayed, NotificationChannel.Sms, NotificationAudience.Receiver),
        (NotificationEvent.ShipmentBooked, NotificationChannel.Sms, NotificationAudience.Sender),
        (NotificationEvent.Delivered, NotificationChannel.Sms, NotificationAudience.Sender),
        (NotificationEvent.ReturnInitiated, NotificationChannel.Sms, NotificationAudience.Sender),
        (NotificationEvent.ShipmentBooked, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.PickedUp, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.Delivered, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.DeliveryFailed, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.Delayed, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.ReturnInitiated, NotificationChannel.Email, NotificationAudience.Sender),
        (NotificationEvent.ShipmentBooked, NotificationChannel.Email, NotificationAudience.Receiver),
        (NotificationEvent.Dispatched, NotificationChannel.Email, NotificationAudience.Receiver),
        (NotificationEvent.OutForDelivery, NotificationChannel.Email, NotificationAudience.Receiver),
        (NotificationEvent.Delivered, NotificationChannel.Email, NotificationAudience.Receiver),
        (NotificationEvent.Delayed, NotificationChannel.Email, NotificationAudience.Receiver),
    ];

    public sealed record Definition(NotificationEvent Event, NotificationChannel Channel, NotificationAudience Audience, string? Subject, string Body, bool IsActive);

    public static IReadOnlyList<Definition> All { get; } = Build();

    private static List<Definition> Build()
    {
        var list = new List<Definition>();
        foreach (var e in Enum.GetValues<NotificationEvent>())
        foreach (var channel in Enum.GetValues<NotificationChannel>())
        foreach (var audience in Enum.GetValues<NotificationAudience>())
        {
            var phrase = Phrase(e);
            var active = ActiveByDefault.Contains((e, channel, audience));
            list.Add(channel == NotificationChannel.Sms
                ? new Definition(e, channel, audience, null,
                    "{{CompanyName}}: Shipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} " + phrase + ". Track: {{TrackingUrl}}", active)
                : new Definition(e, channel, audience, "Shipment {{TrackingNumber}}: {{Status}}",
                    "Hello {{RecipientName}},\n\nShipment {{TrackingNumber}} from {{OriginCity}} to {{DestinationCity}} " + phrase + ".\n\n" +
                    "Expected delivery: {{ExpectedDeliveryDate}}\nTrack it any time: {{TrackingUrl}}\n\n{{CompanyName}}\nThis is an automated message. Please do not reply.", active));
        }
        return list;
    }

    private static string Phrase(NotificationEvent e) => e switch
    {
        NotificationEvent.ShipmentBooked => "has been booked",
        NotificationEvent.PickedUp => "has been picked up",
        NotificationEvent.Dispatched => "is on its way",
        NotificationEvent.ArrivedAtDestination => "has reached our {{DestinationCity}} hub",
        NotificationEvent.OutForDelivery => "is out for delivery today",
        NotificationEvent.Delivered => "has been delivered",
        NotificationEvent.DeliveryFailed => "could not be delivered today. We will try again",
        NotificationEvent.Delayed => "is running late. We are working to deliver it as soon as possible",
        NotificationEvent.ReturnInitiated => "is being returned to the sender",
        _ => "has been updated",
    };

    /// <summary>Creates the billing settings row and any missing templates. Safe to run on every start.</summary>
    public static async Task SeedAsync(AppDbContext db, CancellationToken ct = default)
    {
        if (!await db.BillingSettings.AnyAsync(ct)) db.BillingSettings.Add(BillingSettings.CreateDefault());
        var existing = (await db.NotificationTemplates.Select(t => new { t.Event, t.Channel, t.Audience }).ToListAsync(ct))
            .Select(t => (t.Event, t.Channel, t.Audience)).ToHashSet();
        foreach (var d in All.Where(d => !existing.Contains((d.Event, d.Channel, d.Audience))))
            db.NotificationTemplates.Add(NotificationTemplate.Create(d.Event, d.Channel, d.Audience, d.Subject, d.Body, d.IsActive, null));
        await db.SaveChangesAsync(ct);
    }
}
