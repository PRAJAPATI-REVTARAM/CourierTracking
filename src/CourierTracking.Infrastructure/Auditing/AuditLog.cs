using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Auditing;

/// <summary>
/// One row of the central audit log. Written in the same transaction as the change it describes (data changes) or on
/// its own (security events such as sign-ins). The application never updates or deletes rows; see
/// docs/Database for the optional DENY UPDATE, DELETE grant that makes the table append-only for the application login.
/// </summary>
public sealed class AuditLog
{
    public long Id { get; set; }
    public DateTime OccurredUtc { get; set; }
    /// <summary>Security or Data (see AuditCategories).</summary>
    public string Category { get; set; } = "";
    public string Action { get; set; } = "";
    /// <summary>Who acted: an account id, or null for an anonymous visitor or a background job.</summary>
    public string? UserId { get; set; }
    /// <summary>The account's sign-in name at the time, or "system" for background work.</summary>
    public string? UserName { get; set; }
    public string? EntityType { get; set; }
    public string? EntityId { get; set; }
    /// <summary>A human label for the record: tracking number, invoice number, branch code or account email.</summary>
    public string? EntityLabel { get; set; }
    public Guid? BranchId { get; set; }
    public string? Summary { get; set; }
    /// <summary>Changed values as JSON: [{"Property":"…","Old":"…","New":"…"}]. Secrets are recorded as "(changed)".</summary>
    public string? Changes { get; set; }
    public string? IpAddress { get; set; }
    /// <summary>The request's trace id, to find the matching log lines.</summary>
    public string? CorrelationId { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<AuditLog>(e =>
    {
        e.ToTable("AuditLogs");
        e.HasKey(x => x.Id);
        e.Property(x => x.Category).HasMaxLength(20).IsUnicode(false).IsRequired();
        e.Property(x => x.Action).HasMaxLength(40).IsUnicode(false).IsRequired();
        e.Property(x => x.UserId).HasMaxLength(450);
        e.Property(x => x.UserName).HasMaxLength(256);
        e.Property(x => x.EntityType).HasMaxLength(60).IsUnicode(false);
        e.Property(x => x.EntityId).HasMaxLength(100);
        e.Property(x => x.EntityLabel).HasMaxLength(200);
        e.Property(x => x.Summary).HasMaxLength(500);
        e.Property(x => x.IpAddress).HasMaxLength(45).IsUnicode(false);
        e.Property(x => x.CorrelationId).HasMaxLength(64).IsUnicode(false);
        // Newest first, optionally narrowed by category; record history; one person's activity.
        e.HasIndex(x => new { x.OccurredUtc, x.Category });
        e.HasIndex(x => new { x.EntityType, x.EntityId, x.OccurredUtc });
        e.HasIndex(x => new { x.UserId, x.OccurredUtc });
    });
}

/// <summary>Who is acting, captured when the audit row is written.</summary>
public sealed record AuditActor(string? UserId, string? UserName, string? IpAddress, string? CorrelationId)
{
    public static readonly AuditActor System = new(null, "system", null, null);
}

/// <summary>Supplies the current actor. Hosts implement it from the HTTP request; background work falls back to <see cref="AuditActor.System"/>.</summary>
public interface IAuditActorAccessor
{
    AuditActor Current { get; }
}

public sealed class SystemAuditActorAccessor : IAuditActorAccessor
{
    public AuditActor Current => AuditActor.System;
}
