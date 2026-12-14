using System.Text.Json;
using CourierTracking.Contracts.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Auditing;

/// <summary>
/// Writes security events (sign-ins, lockouts, token use, MFA changes, access denied, exports) to the audit log.
/// Each event is saved on its own short-lived context, so it is recorded even when the request that triggered it fails,
/// and never mixes with the caller's unit of work. A failure to write is logged and does not break the request.
/// </summary>
public sealed class AuditTrail(IDbContextFactory<AppDbContext> dbFactory, IAuditActorAccessor actors, TimeProvider time, ILogger<AuditTrail> log)
{
    /// <param name="action">One of <see cref="AuditActions"/>.</param>
    /// <param name="userId">The account the event is about. When someone else is signed in and acting on it (an administrator
    /// resetting MFA), the actor is recorded as the user and this account as the record.</param>
    /// <param name="userName">That account's sign-in name; null for an unknown account (the attempted name is not stored).</param>
    public async Task SecurityAsync(string action, string? userId, string? userName, string? summary = null,
        string? entityType = null, string? entityId = null, string? entityLabel = null, IReadOnlyDictionary<string, string?>? details = null,
        CancellationToken ct = default)
    {
        var actor = actors.Current;
        var actingOnOther = actor.UserId is not null && userId is not null && actor.UserId != userId;
        if (actingOnOther && entityType is null) (entityType, entityId, entityLabel) = ("StaffAccount", userId, userName);
        try
        {
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            db.AuditLogs.Add(new AuditLog
            {
                OccurredUtc = time.GetUtcNow().UtcDateTime,
                Category = AuditCategories.Security,
                Action = action,
                // Who acted: the signed-in person, or for sign-in and token events (no one signed in yet) the account itself.
                UserId = actor.UserId ?? userId,
                UserName = actor.UserId is not null ? actor.UserName : userName,
                EntityType = entityType,
                EntityId = entityId,
                EntityLabel = entityLabel,
                Summary = summary is { Length: > 500 } ? summary[..499] + "…" : summary,
                Changes = details is null || details.Count == 0 ? null
                    : JsonSerializer.Serialize(details.Select(d => new AuditChangeDto(d.Key, null, d.Value)).ToList()),
                IpAddress = actor.IpAddress,
                CorrelationId = actor.CorrelationId,
            });
            // Never part of a data change, so the data interceptor has nothing to add; suppression just skips its scan.
            using (AuditSuppression.Begin())
                await db.SaveChangesAsync(CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogError(ex, "Could not write security audit event {Action} for user {UserId}.", action, userId);
        }
    }
}
