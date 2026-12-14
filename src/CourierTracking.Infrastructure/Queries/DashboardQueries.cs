using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>
/// Dashboard figures computed with SQL aggregation (COUNT/SUM/AVG/GROUP BY). Daily series are grouped into 15-minute UTC
/// buckets in SQL and then assigned to business-local days, so "today" follows the configured time zone rather than UTC.
/// </summary>
public sealed class DashboardQueries(AppDbContext db, OperationsClock clock, ShipmentQueries shipments)
{
    private const int BucketMinutes = 15;

    public async Task<DashboardDto> GetAsync(DashboardRange range, Guid? branchId, CancellationToken ct)
    {
        var today = clock.Today;
        var (start, end) = (range.StartUtc, range.EndUtc);
        var scoped = db.Shipments.AsNoTracking().Where(x => branchId == null || x.BranchId == branchId);
        var events = db.TrackingEvents.AsNoTracking().Where(e => e.OccurredUtc >= start && e.OccurredUtc < end)
            .Where(e => branchId == null || e.Shipment.BranchId == branchId);

        var statusCounts = await scoped.GroupBy(x => x.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        int Snapshot(params ShipmentStatus[] s) => statusCounts.Where(x => s.Contains(x.Key)).Sum(x => x.Count);

        var bookings = await scoped.CountAsync(x => x.BookedUtc >= start && x.BookedUtc < end, ct);
        var delivered = await scoped.CountAsync(x => x.DeliveredUtc >= start && x.DeliveredUtc < end, ct);
        var delayed = await scoped.CountAsync(ShipmentQueries.Delayed(today), ct);
        var codInPipeline = await scoped.Where(ShipmentQueries.Active()).Where(x => x.PaymentMode == PaymentMode.CashOnDelivery).SumAsync(x => x.CodAmount, ct);

        ShipmentStatus[] eventStatuses = [ShipmentStatus.Delivered, ShipmentStatus.DeliveryFailed, ShipmentStatus.Returned, ShipmentStatus.Cancelled];
        var eventCounts = await events.Where(e => eventStatuses.Contains(e.Status)).GroupBy(e => e.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key, x => x.Count, ct);
        int Events(ShipmentStatus s) => eventCounts.GetValueOrDefault(s);
        var attempts = Events(ShipmentStatus.Delivered) + Events(ShipmentStatus.DeliveryFailed);

        var averageMinutes = await scoped.Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end)
            .Select(x => (double?)EF.Functions.DateDiffMinute(x.BookedUtc, x.DeliveredUtc!.Value)).AverageAsync(ct);

        // SLA needs each delivery's local date compared with its expected date; only two small columns per row are read.
        var slaRows = await scoped.Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end && x.ExpectedDeliveryDate != null)
            .Select(x => new { x.BranchId, Expected = x.ExpectedDeliveryDate!.Value, Delivered = x.DeliveredUtc!.Value }).ToListAsync(ct);
        var onTime = slaRows.Select(x => new { x.BranchId, OnTime = clock.LocalDate(x.Delivered) <= x.Expected }).ToList();

        var activeBranches = branchId is null ? await db.Branches.CountAsync(b => b.IsActive, ct) : 1;

        var kpis = new DashboardKpisDto(
            TotalShipments: statusCounts.Sum(x => x.Count), Bookings: bookings,
            PendingPickup: Snapshot(ShipmentStatus.Booked, ShipmentStatus.PickupScheduled, ShipmentStatus.PickupFailed),
            InTransit: Snapshot(ShipmentStatus.PickedUp, ShipmentStatus.ReceivedAtOrigin, ShipmentStatus.InTransit, ShipmentStatus.ArrivedAtDestination),
            OutForDelivery: Snapshot(ShipmentStatus.OutForDelivery), Delivered: delivered, Delayed: delayed,
            Returned: Events(ShipmentStatus.Returned), FailedDeliveryAttempts: Events(ShipmentStatus.DeliveryFailed), Cancelled: Events(ShipmentStatus.Cancelled),
            ActiveBranches: activeBranches, CodInPipeline: codInPipeline,
            DeliveryAttemptSuccessRate: attempts == 0 ? null : Math.Round(100d * Events(ShipmentStatus.Delivered) / attempts, 1),
            AverageDeliveryHours: averageMinutes is { } m ? Math.Round(m / 60d, 1) : null,
            SlaCompliance: onTime.Count == 0 ? null : Math.Round(100d * onTime.Count(x => x.OnTime) / onTime.Count, 1),
            SlaMeasured: onTime.Count,
            Exceptions: Snapshot([.. ShipmentLifecycle.HoldStatuses]), ReturnsInProgress: Snapshot(ShipmentStatus.ReturnInitiated));

        var daily = await DailyAsync(scoped, range, ct);

        var topDestinations = await scoped.Where(x => x.BookedUtc >= start && x.BookedUtc < end)
            .GroupBy(x => x.DestinationCity)
            .OrderByDescending(g => g.Count()).ThenBy(g => g.Key).Take(5)
            .Select(g => new CityCountDto(g.Key, g.Count()))
            .ToListAsync(ct);

        var branchRows = branchId is not null ? [] : await BranchPerformanceAsync(scoped, start, end, today, onTime.Select(x => (x.BranchId, x.OnTime)).ToList(), ct);

        var statuses = Enum.GetValues<ShipmentStatus>()
            .Select(s => new StatusCountDto(s.ToString(), Snapshot(s))).ToList();
        var branchName = branchId is null ? null : await db.Branches.Where(b => b.Id == branchId).Select(b => b.Name).SingleOrDefaultAsync(ct);

        return new DashboardDto(range.Preset, range.Label, range.From, range.To, branchName, clock.UtcNow, clock.ZoneLabel,
            kpis, daily, statuses, branchRows, topDestinations,
            await shipments.LatestAsync(scoped, 8, ct), await shipments.MostOverdueAsync(scoped, 8, ct));
    }

    private async Task<List<DailyTrendDto>> DailyAsync(IQueryable<Shipment> scoped, DashboardRange range, CancellationToken ct)
    {
        var (start, end) = (range.StartUtc, range.EndUtc);
        var booked = await scoped.Where(x => x.BookedUtc >= start && x.BookedUtc < end)
            .GroupBy(x => EF.Functions.DateDiffMinute(start, x.BookedUtc) / BucketMinutes)
            .Select(g => new { Bucket = g.Key, Count = g.Count() }).ToListAsync(ct);
        var delivered = await scoped.Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end)
            .GroupBy(x => EF.Functions.DateDiffMinute(start, x.DeliveredUtc!.Value) / BucketMinutes)
            .Select(g => new { Bucket = g.Key, Count = g.Count() }).ToListAsync(ct);

        DateOnly Day(int bucket) => clock.LocalDate(start.AddMinutes(bucket * BucketMinutes));
        var bookedByDay = booked.GroupBy(x => Day(x.Bucket)).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        var deliveredByDay = delivered.GroupBy(x => Day(x.Bucket)).ToDictionary(g => g.Key, g => g.Sum(x => x.Count));
        return range.Days().Select(d => new DailyTrendDto(d, bookedByDay.GetValueOrDefault(d), deliveredByDay.GetValueOrDefault(d))).ToList();
    }

    private async Task<List<BranchPerformanceDto>> BranchPerformanceAsync(IQueryable<Shipment> scoped, DateTime start, DateTime end, DateOnly today,
        List<(Guid? BranchId, bool OnTime)> onTime, CancellationToken ct)
    {
        // Three grouped queries, each reading only its own index range (bookings in the period, deliveries in the period,
        // open shipments), instead of one pass over every shipment ever booked.
        var booked = await scoped.Where(x => x.BookedUtc >= start && x.BookedUtc < end)
            .GroupBy(x => x.BranchId).Select(g => new { BranchId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var delivered = await scoped.Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end)
            .GroupBy(x => x.BranchId).Select(g => new { BranchId = g.Key, Count = g.Count() }).ToListAsync(ct);
        var open = await scoped.Where(ShipmentQueries.Active())
            .GroupBy(x => x.BranchId).Select(g => new { BranchId = g.Key, Active = g.Count(), Delayed = g.Count(x => x.ExpectedDeliveryDate < today) }).ToListAsync(ct);
        var rows = booked.Select(x => x.BranchId).Concat(delivered.Select(x => x.BranchId)).Concat(open.Select(x => x.BranchId)).Distinct()
            .Select(id => new
            {
                BranchId = id,
                Booked = booked.FirstOrDefault(x => x.BranchId == id)?.Count ?? 0,
                Delivered = delivered.FirstOrDefault(x => x.BranchId == id)?.Count ?? 0,
                Active = open.FirstOrDefault(x => x.BranchId == id)?.Active ?? 0,
                Delayed = open.FirstOrDefault(x => x.BranchId == id)?.Delayed ?? 0,
            }).ToList();
        var branches = await db.Branches.AsNoTracking().Select(b => new { b.Id, b.Code, b.Name }).ToDictionaryAsync(b => b.Id, ct);

        return rows.Where(r => r.Booked + r.Delivered + r.Active > 0).Select(r =>
        {
            var measured = onTime.Where(x => x.BranchId == r.BranchId).ToList();
            var branch = r.BranchId is { } id && branches.TryGetValue(id, out var b) ? b : null;
            return new BranchPerformanceDto(r.BranchId, branch?.Code ?? "—", branch?.Name ?? "Central / unassigned",
                r.Booked, r.Delivered, r.Active, r.Delayed,
                measured.Count == 0 ? null : Math.Round(100d * measured.Count(x => x.OnTime) / measured.Count, 1));
        }).OrderByDescending(x => x.Booked).ThenBy(x => x.BranchCode).ToList();
    }
}
