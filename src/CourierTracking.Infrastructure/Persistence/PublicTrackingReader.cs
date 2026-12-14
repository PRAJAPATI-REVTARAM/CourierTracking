using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Tracking;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Single-round-trip, no-tracking projection for anonymous tracking. Seeks the unique
/// <c>IX_Shipments_TrackingNumber</c> index and the <c>(ShipmentId, OccurredUtc)</c> events index.
/// Only public-safe columns are selected: names and event descriptions never leave SQL Server.
/// </summary>
public sealed class PublicTrackingReader(AppDbContext db, OperationsClock clock) : IPublicTrackingReader
{
    public async Task<TrackingSnapshot?> FindAsync(string normalizedTrackingNumber, CancellationToken ct)
    {
        var row = await db.Shipments
            .AsNoTracking()
            .Where(s => s.TrackingNumber == normalizedTrackingNumber)
            .Select(s => new
            {
                s.TrackingNumber,
                s.Status,
                s.OriginCity,
                s.DestinationCity,
                s.BookedUtc,
                s.DeliveredUtc,
                s.ServiceType,
                PackageCount = s.Package.Count,
                s.ExpectedDeliveryDate,
                s.HeldFromStatus,
                Events = s.Events
                    .OrderBy(e => e.OccurredUtc)
                    .Select(e => new TrackingSnapshotEvent(e.Status, e.Location, e.OccurredUtc))
                    .ToList(),
            })
            .SingleOrDefaultAsync(ct);

        return row is null
            ? null
            : new TrackingSnapshot(row.TrackingNumber, row.Status, row.OriginCity, row.DestinationCity,
                row.BookedUtc, row.DeliveredUtc, row.Events, row.ServiceType, row.PackageCount, row.ExpectedDeliveryDate,
                row.HeldFromStatus,
                // Running late: past the expected date in the business time zone (the projection ignores it once terminal).
                IsRunningLate: row.ExpectedDeliveryDate is { } expected && expected < clock.Today);
    }
}
