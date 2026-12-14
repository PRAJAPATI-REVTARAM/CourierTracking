using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// The outcome of a create request sent with an Idempotency-Key header. A retry with the same key (a double click, a
/// timeout, a mobile app resending) gets the stored response instead of creating a second shipment, invoice or manifest.
/// Keys are per account and expire after 24 hours.
/// </summary>
public sealed class IdempotencyRecord
{
    public long Id { get; set; }
    public string UserId { get; set; } = "";
    public string Key { get; set; } = "";
    /// <summary>Method and route, e.g. "POST /api/v1/shipments": a key cannot be replayed on another endpoint.</summary>
    public string Endpoint { get; set; } = "";
    /// <summary>SHA-256 of the request body: the same key with a different body is refused.</summary>
    public byte[] RequestHash { get; set; } = [];
    /// <summary>Null while the first request is still running.</summary>
    public int? StatusCode { get; set; }
    public string? ResponseBody { get; set; }
    public string? Location { get; set; }
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<IdempotencyRecord>(e =>
    {
        e.ToTable("IdempotencyRecords");
        e.HasKey(x => x.Id);
        e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
        e.Property(x => x.Key).HasMaxLength(100).IsRequired();
        e.Property(x => x.Endpoint).HasMaxLength(200).IsUnicode(false).IsRequired();
        e.Property(x => x.RequestHash).HasMaxLength(32).IsFixedLength().IsRequired();
        e.Property(x => x.Location).HasMaxLength(500);
        // The unique index is what makes two simultaneous requests with one key safe: only one insert wins.
        e.HasIndex(x => new { x.UserId, x.Key }).IsUnique();
        e.HasIndex(x => x.ExpiresUtc);
    });
}
