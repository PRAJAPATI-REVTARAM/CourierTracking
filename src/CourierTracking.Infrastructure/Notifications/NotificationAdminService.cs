using CourierTracking.Application.Features.Notifications;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Billing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Notifications;

/// <summary>Administrator tools: templates, the message queue (including failed messages), opt-outs and provider status.</summary>
public sealed class NotificationAdminService(AppDbContext db, NotificationTemplateCache cache, INotificationProviderRegistry providers,
    IOptions<NotificationOptions> options, TimeProvider time)
{
    public async Task<NotificationTemplatesDto> TemplatesAsync(CancellationToken ct)
    {
        var rows = await db.NotificationTemplates.AsNoTracking().ToListAsync(ct);
        var list = rows.OrderBy(t => t.Event).ThenBy(t => t.Channel).ThenBy(t => t.Audience)
            .Select(t => new NotificationTemplateDto(t.Id, t.Event.ToString(), NotificationEvents.Describe(t.Event), t.Channel.ToString(), t.Audience.ToString(),
                t.Subject, t.Body, t.IsActive, t.UpdatedUtc, BillingText.Version(t.RowVersion))).ToList();
        return new NotificationTemplatesDto(list, [.. NotificationTemplateText.Placeholders], Providers());
    }

    public List<NotificationProviderDto> Providers() =>
        [.. new[] { NotificationChannel.Email, NotificationChannel.Sms }.Select(c => providers.For(c) is { } p
            ? new NotificationProviderDto(c.ToString(), p.Name, true, p.IsDevelopmentOnly)
            : new NotificationProviderDto(c.ToString(), "Not configured", false, false))];

    public async Task SaveTemplateAsync(Guid id, SaveNotificationTemplateRequest r, string userId, CancellationToken ct)
    {
        var t = await db.NotificationTemplates.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Template not found.");
        BillingText.ExpectVersion(db, t, r.RowVersion);
        t.Update(r.Subject, r.Body, r.IsActive, userId);
        await BillingText.SaveAsync(db, "The template was changed by someone else. Reload it and try again.", ct);
        cache.Invalidate();
    }

    /// <summary>Renders a draft with sample values (no real customer data).</summary>
    public PreviewTemplateDto Preview(PreviewTemplateRequest r)
    {
        var channel = BillingText.Parse<NotificationChannel>(r.Channel, "Choose email or SMS.");
        var o = options.Value;
        var status = Enum.TryParse<NotificationEvent>(r.Event, true, out var ev) && Enum.IsDefined(ev) ? NotificationEvents.Describe(ev) : "Out for delivery";
        var values = new Dictionary<string, string>
        {
            ["TrackingNumber"] = "CRX2026000123", ["RecipientName"] = "Asha Rao", ["SenderName"] = "Asha Rao", ["ReceiverName"] = "Vikram Singh",
            ["OriginCity"] = "Gurugram", ["DestinationCity"] = "Jaipur", ["Status"] = status, ["ExpectedDeliveryDate"] = "14 Dec 2026",
            ["TrackingUrl"] = string.IsNullOrWhiteSpace(o.TrackingUrlTemplate) ? "" : o.TrackingUrlTemplate.Replace("{trackingNumber}", "CRX2026000123", StringComparison.Ordinal),
            ["CompanyName"] = o.CompanyName,
        };
        var body = NotificationTemplateText.Render(r.Body ?? "", values).Trim();
        var subject = channel == NotificationChannel.Email ? NotificationTemplateText.Render(r.Subject ?? "", values).Trim() : null;
        var unknown = NotificationTemplateText.UnknownPlaceholders(r.Body).Concat(NotificationTemplateText.UnknownPlaceholders(r.Subject)).Distinct().ToList();
        return new PreviewTemplateDto(subject, body, body.Length, unknown);
    }

    public async Task<NotificationMessagesDto> MessagesAsync(string? status, string? channel, string? q, Guid? shipmentId, int page, int pageSize, CancellationToken ct)
    {
        (page, pageSize) = (Math.Max(1, page), Math.Clamp(pageSize, 1, BillingQueries.MaxPageSize));
        var query = db.NotificationMessages.AsNoTracking();
        if (shipmentId is not null) query = query.Where(m => m.ShipmentId == shipmentId);
        if (!string.IsNullOrWhiteSpace(channel)) { var c = BillingText.Parse<NotificationChannel>(channel, "Unknown channel."); query = query.Where(m => m.Channel == c); }
        if (!string.IsNullOrWhiteSpace(q)) { var term = q.Trim(); query = query.Where(m => m.TrackingNumber.Contains(term) || m.Recipient.Contains(term)); }
        var counts = await query.GroupBy(m => m.Status).Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        if (!string.IsNullOrWhiteSpace(status)) { var s = BillingText.Parse<NotificationStatus>(status, "Unknown status."); query = query.Where(m => m.Status == s); }
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(m => m.CreatedUtc).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var items = rows.Select(m => new NotificationMessageDto(m.Id, m.ShipmentId, m.TrackingNumber, m.Event.ToString(), NotificationEvents.Describe(m.Event),
            m.Channel.ToString(), m.Audience.ToString(), m.Recipient, m.Status.ToString(), m.Attempts, m.CreatedUtc, m.NextAttemptUtc, m.CompletedUtc,
            m.LastError, m.Subject, m.Body, m.Status is NotificationStatus.Failed or NotificationStatus.Skipped, m.Status == NotificationStatus.Pending)).ToList();
        int Count(NotificationStatus s) => counts.GetValueOrDefault(s);
        return new NotificationMessagesDto(new NotificationStatusCountsDto(Count(NotificationStatus.Pending), Count(NotificationStatus.Sent),
            Count(NotificationStatus.Failed), Count(NotificationStatus.Skipped), Count(NotificationStatus.Cancelled)),
            new PagedResult<NotificationMessageDto>(total, page, pageSize, items));
    }

    public async Task<List<NotificationAttemptDto>> AttemptsAsync(Guid messageId, CancellationToken ct) =>
        await db.NotificationAttempts.AsNoTracking().Where(a => a.MessageId == messageId).OrderBy(a => a.Id)
            .Select(a => new NotificationAttemptDto(a.Number, a.Succeeded, a.Error, a.ProviderMessageId, a.DurationMs, a.AttemptedUtc)).ToListAsync(ct);

    public async Task RetryAsync(Guid id, CancellationToken ct)
    {
        var m = await db.NotificationMessages.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Message not found.");
        m.Retry(time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
    }

    /// <summary>Retries every failed message (the failed queue), at most 500 at a time.</summary>
    public async Task<int> RetryFailedAsync(CancellationToken ct)
    {
        var failed = await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Failed).OrderBy(m => m.CreatedUtc).Take(500).ToListAsync(ct);
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var m in failed) m.Retry(now);
        await db.SaveChangesAsync(ct);
        return failed.Count;
    }

    public async Task CancelAsync(Guid id, CancellationToken ct)
    {
        var m = await db.NotificationMessages.SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Message not found.");
        if (m.LockedUntilUtc > time.GetUtcNow().UtcDateTime) throw new Domain.BusinessRuleException("This message is being sent right now.");
        m.Cancel(time.GetUtcNow().UtcDateTime);
        await db.SaveChangesAsync(ct);
    }

    public async Task<List<NotificationOptOutDto>> OptOutsAsync(string? q, CancellationToken ct)
    {
        var query = db.NotificationOptOuts.AsNoTracking();
        if (!string.IsNullOrWhiteSpace(q)) { var term = q.Trim().ToLowerInvariant(); query = query.Where(x => x.Address.Contains(term)); }
        return await query.OrderByDescending(x => x.CreatedUtc).Take(500)
            .Select(x => new NotificationOptOutDto(x.Id, x.Channel.ToString(), x.Address, x.Reason, x.CreatedUtc)).ToListAsync(ct);
    }

    public async Task<Guid> AddOptOutAsync(CreateOptOutRequest r, string userId, CancellationToken ct)
    {
        var channel = BillingText.Parse<NotificationChannel>(r.Channel, "Choose email or SMS.");
        var optOut = NotificationOptOut.Create(channel, r.Address, r.Reason, userId, options.Value.DefaultCountryCode);
        var existing = await db.NotificationOptOuts.Where(x => x.Channel == channel && x.Address == optOut.Address).Select(x => (Guid?)x.Id).SingleOrDefaultAsync(ct);
        if (existing is { } id) return id;
        db.NotificationOptOuts.Add(optOut);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (InvoiceService.IsDuplicate(ex)) { /* added at the same moment by someone else */ }
        // Messages already waiting for this address are cancelled rather than left to be skipped later.
        var now = time.GetUtcNow().UtcDateTime;
        await db.NotificationMessages.Where(m => m.Status == NotificationStatus.Pending && m.Channel == channel && m.Recipient == optOut.Address && (m.LockedUntilUtc == null || m.LockedUntilUtc < now))
            .ExecuteUpdateAsync(u => u.SetProperty(m => m.Status, NotificationStatus.Cancelled).SetProperty(m => m.CompletedUtc, now)
                .SetProperty(m => m.LastError, "The recipient asked not to receive these messages."), ct);
        return optOut.Id;
    }

    public async Task RemoveOptOutAsync(Guid id, CancellationToken ct)
    {
        var deleted = await db.NotificationOptOuts.Where(x => x.Id == id).ExecuteDeleteAsync(ct);
        if (deleted == 0) throw new KeyNotFoundException("Opt-out not found.");
    }
}
