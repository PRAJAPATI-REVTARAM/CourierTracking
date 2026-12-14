using System.Diagnostics;
using System.Globalization;
using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Application.Features.Notifications;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Notifications;

/// <summary>Active templates, cached briefly. Saving a template through the API clears the cache in that process.</summary>
public sealed class NotificationTemplateCache(IMemoryCache cache)
{
    private const string Key = "notification-templates:active";
    private static readonly TimeSpan Lifetime = TimeSpan.FromSeconds(60);

    public sealed record Entry(string? Subject, string Body);

    public async Task<IReadOnlyDictionary<(NotificationEvent, NotificationChannel, NotificationAudience), Entry>> ActiveAsync(AppDbContext db, CancellationToken ct)
    {
        if (cache.TryGetValue(Key, out IReadOnlyDictionary<(NotificationEvent, NotificationChannel, NotificationAudience), Entry>? hit) && hit is not null) return hit;
        var rows = await db.NotificationTemplates.AsNoTracking().Where(t => t.IsActive)
            .Select(t => new { t.Event, t.Channel, t.Audience, t.Subject, t.Body }).ToListAsync(ct);
        var map = rows.ToDictionary(r => (r.Event, r.Channel, r.Audience), r => new Entry(r.Subject, r.Body));
        cache.Set(Key, (IReadOnlyDictionary<(NotificationEvent, NotificationChannel, NotificationAudience), Entry>)map, Lifetime);
        return map;
    }

    public void Invalidate() => cache.Remove(Key);
}

/// <summary>Decides which messages a shipment event produces and adds them to the outbox in the caller's unit of work.</summary>
public sealed class NotificationQueue(INotificationProviderRegistry providers, NotificationTemplateCache templates, IOptions<NotificationOptions> options, TimeProvider time)
{
    private static readonly NotificationAudience[] Audiences = [NotificationAudience.Sender, NotificationAudience.Receiver];
    private static readonly NotificationChannel[] Channels = [NotificationChannel.Email, NotificationChannel.Sms];

    public bool Enabled => options.Value.Enabled && Channels.Any(c => providers.For(c) is not null);

    /// <summary>
    /// Queues one message per configured channel and audience with an active template and a usable address. Events sent once
    /// per shipment are skipped if already queued. Returns the number queued. Nothing here sends anything.
    /// </summary>
    public async Task<int> QueueAsync(AppDbContext db, Shipment s, NotificationEvent e, bool shipmentIsNew, CancellationToken ct)
    {
        if (!Enabled) return 0;
        var active = await templates.ActiveAsync(db, ct);
        var now = time.GetUtcNow().UtcDateTime;
        var queued = 0;
        foreach (var channel in Channels)
        {
            if (providers.For(channel) is null) continue;
            foreach (var audience in Audiences)
            {
                if (!active.ContainsKey((e, channel, audience))) continue;
                var contact = audience == NotificationAudience.Sender ? s.Sender : s.Receiver;
                var address = NotificationOptOut.Normalize(channel, channel == NotificationChannel.Email ? contact.Email : contact.Mobile, options.Value.DefaultCountryCode);
                if (address is null) continue;
                if (NotificationEvents.OncePerShipment(e))
                {
                    if (db.ChangeTracker.Entries<NotificationMessage>().Any(m => m.Entity.ShipmentId == s.Id && m.Entity.Event == e && m.Entity.Channel == channel && m.Entity.Audience == audience)) continue;
                    if (!shipmentIsNew && await db.NotificationMessages.AsNoTracking().AnyAsync(m => m.ShipmentId == s.Id && m.Event == e && m.Channel == channel && m.Audience == audience, ct)) continue;
                }
                db.NotificationMessages.Add(NotificationMessage.Queue(s.Id, s.TrackingNumber, e, channel, audience, address, now));
                queued++;
            }
        }
        return queued;
    }
}

/// <summary>
/// Transactional outbox: when tracking events are saved, the matching customer messages are written in the same
/// transaction, so a committed status change always has its messages and a rolled-back one never does. Sending happens later
/// in <see cref="NotificationDispatcher"/>. Any failure here is logged and swallowed: notifications never block or roll back
/// a valid shipment change.
/// </summary>
public sealed class NotificationOutboxInterceptor(NotificationQueue queue, ILogger<NotificationOutboxInterceptor> log) : SaveChangesInterceptor
{
    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        // All application code saves asynchronously; a synchronous save still gets its messages.
        SavingChangesAsync(eventData, result).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (eventData.Context is not AppDbContext db || !queue.Enabled) return result;
        try
        {
            db.ChangeTracker.DetectChanges();
            var added = db.ChangeTracker.Entries<TrackingEvent>().Where(e => e.State == EntityState.Added).Select(e => e.Entity).ToList();
            foreach (var ev in added)
            {
                if (NotificationEvents.ForStatus(ev.Status) is not { } kind) continue;
                var shipment = db.ChangeTracker.Entries<Shipment>().FirstOrDefault(x => x.Entity.Id == ev.ShipmentId);
                if (shipment is null) { log.LogWarning("No tracked shipment for event {EventId}; no notification queued.", ev.Id); continue; }
                await queue.QueueAsync(db, shipment.Entity, kind, shipment.State == EntityState.Added, ct);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Queueing customer notifications failed; the shipment change is saved without them.");
            foreach (var m in db.ChangeTracker.Entries<NotificationMessage>().Where(m => m.State == EntityState.Added).ToList()) m.State = EntityState.Detached;
        }
        return result;
    }
}

/// <summary>
/// Sends queued messages. Each pass claims a batch with a time-limited lease (so several API instances never send the same
/// message), renders it with the current template, checks opt-outs, sends through the channel's provider and records the
/// attempt. Transient failures are retried with growing delays (1, 5, 15, 60 minutes); after five attempts the message is
/// Failed and appears in the failed queue for an administrator to retry.
/// </summary>
public sealed class NotificationDispatcher(IServiceScopeFactory scopes, IOptions<NotificationOptions> options, TimeProvider time, ILogger<NotificationDispatcher> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try { await Task.Delay(TimeSpan.FromSeconds(15), time, stoppingToken); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(options.Value.DispatchIntervalSeconds), time);
        do
        {
            try { while (await RunOnceAsync(stoppingToken) == options.Value.BatchSize) { } }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Notification dispatch pass failed; it will run again shortly."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One dispatch pass. Returns the number of messages processed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var providers = scope.ServiceProvider.GetRequiredService<INotificationProviderRegistry>();
        var templates = scope.ServiceProvider.GetRequiredService<NotificationTemplateCache>();
        var o = options.Value;
        var now = time.GetUtcNow().UtcDateTime;
        var token = Guid.NewGuid();

        var due = await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Pending && m.NextAttemptUtc <= now && (m.LockedUntilUtc == null || m.LockedUntilUtc < now))
            .OrderBy(m => m.NextAttemptUtc).Select(m => m.Id).Take(o.BatchSize).ToListAsync(ct);
        if (due.Count == 0) return 0;
        // The lease is taken with a conditional UPDATE, so of two dispatchers racing for a row only one gets it.
        await db.NotificationMessages.Where(m => due.Contains(m.Id) && m.Status == NotificationStatus.Pending && (m.LockedUntilUtc == null || m.LockedUntilUtc < now))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.LockToken, token).SetProperty(m => m.LockedUntilUtc, now.AddMinutes(o.LeaseMinutes)), ct);
        var claimed = await db.NotificationMessages.Where(m => m.LockToken == token).ToListAsync(ct);
        if (claimed.Count == 0) return 0;

        var active = await templates.ActiveAsync(db, ct);
        var shipmentIds = claimed.Select(m => m.ShipmentId).Distinct().ToList();
        var shipments = await db.Shipments.AsNoTracking().Where(s => shipmentIds.Contains(s.Id))
            .Select(s => new { s.Id, s.TrackingNumber, Sender = s.Sender.Name, Receiver = s.Receiver.Name, s.OriginCity, s.DestinationCity, s.ExpectedDeliveryDate })
            .ToDictionaryAsync(s => s.Id, ct);
        var recipients = claimed.Select(m => m.Recipient).Distinct().ToList();
        var optedOut = (await db.NotificationOptOuts.AsNoTracking().Where(x => recipients.Contains(x.Address)).Select(x => new { x.Channel, x.Address }).ToListAsync(ct))
            .Select(x => (x.Channel, x.Address)).ToHashSet();

        foreach (var m in claimed)
        {
            now = time.GetUtcNow().UtcDateTime;
            var provider = providers.For(m.Channel);
            if (provider is null) { m.Skip($"No {(m.Channel == NotificationChannel.Email ? "email" : "SMS")} provider is configured.", now); continue; }
            if (optedOut.Contains((m.Channel, m.Recipient))) { m.Skip("The recipient asked not to receive these messages.", now); continue; }
            if (!active.TryGetValue((m.Event, m.Channel, m.Audience), out var template)) { m.Skip("The message template is turned off.", now); continue; }
            if (!shipments.TryGetValue(m.ShipmentId, out var s)) { m.Skip("The shipment no longer exists.", now); continue; }

            var values = new Dictionary<string, string>
            {
                ["TrackingNumber"] = s.TrackingNumber,
                ["RecipientName"] = m.Audience == NotificationAudience.Sender ? s.Sender : s.Receiver,
                ["SenderName"] = s.Sender, ["ReceiverName"] = s.Receiver,
                ["OriginCity"] = CityName(s.OriginCity), ["DestinationCity"] = CityName(s.DestinationCity),
                ["Status"] = NotificationEvents.Describe(m.Event),
                ["ExpectedDeliveryDate"] = s.ExpectedDeliveryDate?.ToString("d MMM yyyy", CultureInfo.InvariantCulture) ?? "",
                ["TrackingUrl"] = string.IsNullOrWhiteSpace(o.TrackingUrlTemplate) ? "" : o.TrackingUrlTemplate.Replace("{trackingNumber}", Uri.EscapeDataString(s.TrackingNumber), StringComparison.Ordinal),
                ["CompanyName"] = o.CompanyName,
            };
            var subject = m.Channel == NotificationChannel.Email ? NotificationTemplateText.Render(template.Subject ?? "", values).ReplaceLineEndings(" ").Trim() : null;
            var body = NotificationTemplateText.Render(template.Body, values).Trim();
            m.Rendered(subject, body);

            var start = Stopwatch.GetTimestamp();
            NotificationSendResult result;
            try { result = await provider.SendAsync(new OutgoingNotification(m.Channel, m.Recipient, subject, body, m.Id.ToString("N")), ct); }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning(ex, "{Provider} threw while sending message {MessageId}", provider.Name, m.Id);
                result = NotificationSendResult.Transient("The provider failed unexpectedly.");
            }
            now = time.GetUtcNow().UtcDateTime;
            var elapsed = Stopwatches.ElapsedMs(start);
            db.NotificationAttempts.Add(new NotificationAttempt(m.Id, m.Attempts + 1, result.Succeeded, result.Error, result.ProviderMessageId, elapsed, now));
            CourierTracking.Application.Common.CourierMetrics.NotificationAttempt(m.Channel == NotificationChannel.Sms ? "sms" : "email", result.Succeeded, result.Permanent, elapsed);
            if (result.Succeeded) m.MarkSent(result.ProviderMessageId, now);
            else m.MarkAttemptFailed(result.Error ?? "Unknown error", result.Permanent, now);
            // Saved per message, so a crash part-way through never sends a message twice without a record of it.
            await db.SaveChangesAsync(CancellationToken.None);
        }
        await db.SaveChangesAsync(CancellationToken.None);
        return claimed.Count;
    }

    /// <summary>"Jaipur, Rajasthan, India" becomes "Jaipur": short enough for SMS and the same city name the public tracking page shows.</summary>
    private static string CityName(string city) => city.Split(',', 2)[0].Trim();
}

/// <summary>
/// Queues a one-time "running late" message for shipments still active after their expected delivery date. Only shipments
/// that became late in the last <see cref="NotificationOptions.DelayLookbackDays"/> days are considered, so switching the
/// feature on does not message every old shipment.
/// </summary>
public sealed class DelayedShipmentNotifier(IServiceScopeFactory scopes, IOptions<NotificationOptions> options, TimeProvider time, ILogger<DelayedShipmentNotifier> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!options.Value.Enabled) return;
        try { await Task.Delay(TimeSpan.FromMinutes(1), time, stoppingToken); } catch (OperationCanceledException) { return; }
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(options.Value.DelayCheckIntervalMinutes), time);
        do
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Delayed shipment check failed; it will run again later."); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One pass. Returns the number of shipments marked as notified.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var queue = scope.ServiceProvider.GetRequiredService<NotificationQueue>();
        if (!queue.Enabled) return 0;
        var clock = scope.ServiceProvider.GetRequiredService<OperationsClock>();
        var today = clock.Today;
        var earliest = today.AddDays(-options.Value.DelayLookbackDays);
        var marked = 0;
        while (!ct.IsCancellationRequested)
        {
            var batch = await db.Shipments.Where(ShipmentQueries.Delayed(today)).Where(s => s.DelayNotifiedUtc == null && s.ExpectedDeliveryDate >= earliest)
                .OrderBy(s => s.ExpectedDeliveryDate).Take(100).ToListAsync(ct);
            if (batch.Count == 0) break;
            var now = time.GetUtcNow().UtcDateTime;
            foreach (var s in batch)
            {
                if (!s.MarkDelayNotified(now)) continue;
                await queue.QueueAsync(db, s, NotificationEvent.Delayed, shipmentIsNew: false, ct);
            }
            try { await db.SaveChangesAsync(ct); marked += batch.Count; }
            catch (DbUpdateConcurrencyException)
            {
                // A shipment changed at the same moment; it will be looked at again on the next pass.
                log.LogInformation("A delayed shipment changed during the delay check; retrying on the next pass.");
                break;
            }
            db.ChangeTracker.Clear();
        }
        return marked;
    }
}

/// <summary>
/// Sends delivery codes straight through the SMS (preferred) or email provider. Codes are never written to the outbox or
/// the database. Without a real provider the code is written to the log, which is allowed in Development only.
/// </summary>
public sealed class NotificationOtpSender(INotificationProviderRegistry providers, IOptions<NotificationOptions> options, ILogger<NotificationOtpSender> log) : IDeliveryOtpSender
{
    private INotificationProvider? Real(NotificationChannel c) => providers.For(c) is { IsDevelopmentOnly: false } p ? p : null;

    public bool IsDevelopmentOnly => Real(NotificationChannel.Sms) is null && Real(NotificationChannel.Email) is null;

    public async Task SendAsync(DeliveryOtpMessage message, CancellationToken ct)
    {
        var o = options.Value;
        var text = $"{message.Code} is your delivery code for {o.CompanyName} shipment {message.TrackingNumber}. Share it with the delivery agent only when you receive the parcel. Valid until {message.ExpiresUtc:dd MMM HH:mm} UTC.";
        var mobile = NotificationOptOut.Normalize(NotificationChannel.Sms, message.ReceiverMobile, o.DefaultCountryCode);
        var email = NotificationOptOut.Normalize(NotificationChannel.Email, message.ReceiverEmail);
        var attempts = new List<(INotificationProvider Provider, string Address, string? Subject)>();
        if (mobile is not null && (Real(NotificationChannel.Sms) ?? providers.For(NotificationChannel.Sms)) is { } sms) attempts.Add((sms, mobile, null));
        if (email is not null && (Real(NotificationChannel.Email) ?? providers.For(NotificationChannel.Email)) is { } mail) attempts.Add((mail, email, $"Delivery code for {message.TrackingNumber}"));
        if (attempts.Count == 0)
        {
            if (!IsDevelopmentOnly) throw new InvalidOperationException("The recipient has no mobile number or email address that can receive the code.");
            log.LogWarning("DEVELOPMENT ONLY - delivery code for {TrackingNumber} is {Code} (valid until {ExpiresUtc:u}).", message.TrackingNumber, message.Code, message.ExpiresUtc);
            return;
        }
        foreach (var (provider, address, subject) in attempts.OrderBy(a => a.Provider.IsDevelopmentOnly))
        {
            var result = await provider.SendAsync(new OutgoingNotification(provider.Channel, address, subject, text, "otp-" + message.TrackingNumber), ct);
            if (result.Succeeded) return;
            log.LogWarning("Delivery code for {TrackingNumber} not sent by {Provider}: {Error}", message.TrackingNumber, provider.Name, result.Error);
        }
        throw new InvalidOperationException("The delivery code could not be sent.");
    }
}
