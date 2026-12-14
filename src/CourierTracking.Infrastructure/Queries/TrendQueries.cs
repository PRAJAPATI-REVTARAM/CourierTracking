using System.Linq.Expressions;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>
/// Month-by-month trends for the dashboard. Months follow the business time zone. Each series is one SQL query that
/// groups rows by month index (a CASE expression over the month boundaries), so at most one row per month comes back.
/// </summary>
public sealed class TrendQueries(AppDbContext db, OperationsClock clock)
{
    public const int MaxMonths = 24;

    public async Task<MonthlyTrendsDto> MonthlyAsync(int months, Guid? branchId, CancellationToken ct)
    {
        months = Math.Clamp(months, 1, MaxMonths);
        var today = clock.Today;
        var firstMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(-(months - 1));
        var starts = Enumerable.Range(0, months + 1).Select(i => firstMonth.AddMonths(i)).ToArray(); // last entry = end (exclusive)
        var bounds = starts.Select(clock.StartOfDayUtc).ToArray();
        var (startUtc, endUtc) = (bounds[0], bounds[^1]);

        var shipments = db.Shipments.AsNoTracking().Where(x => branchId == null || x.BranchId == branchId);

        var booked = await CountByMonthAsync(shipments.Where(x => x.BookedUtc >= startUtc && x.BookedUtc < endUtc), x => x.BookedUtc, bounds, ct);
        var delivered = await CountByMonthAsync(shipments.Where(x => x.DeliveredUtc >= startUtc && x.DeliveredUtc < endUtc), x => x.DeliveredUtc!.Value, bounds, ct);

        var attemptEvents = db.TrackingEvents.AsNoTracking()
            .Where(e => e.OccurredUtc >= startUtc && e.OccurredUtc < endUtc && (e.Status == ShipmentStatus.Delivered || e.Status == ShipmentStatus.DeliveryFailed))
            .Where(e => branchId == null || e.Shipment.BranchId == branchId);
        var attempts = await CountByMonthAsync(attemptEvents, e => e.OccurredUtc, bounds, ct);
        var successes = await CountByMonthAsync(attemptEvents.Where(e => e.Status == ShipmentStatus.Delivered), e => e.OccurredUtc, bounds, ct);

        // On time = the delivery's local date is on or before its expected date.
        var measuredRows = shipments.Where(x => x.DeliveredUtc >= startUtc && x.DeliveredUtc < endUtc && x.ExpectedDeliveryDate != null);
        // Counted in SQL: the zone's UTC offsets over the window are worked out here (one offset for zones without daylight
        // saving, a few segments for those with it), so SQL only adds minutes and takes the date. AT TIME ZONE gave the same
        // answer but cost more per row than reading the rows into the app.
        var measured = await CountByMonthAsync(measuredRows, x => x.DeliveredUtc!.Value, bounds, ct);
        var onTime = await CountByMonthAsync(measuredRows.Where(OnTime(clock.Zone, startUtc, endUtc)), x => x.DeliveredUtc!.Value, bounds, ct);
        var sla = measured.ToDictionary(m => m.Key, m => (Measured: m.Value, OnTime: onTime.GetValueOrDefault(m.Key)));

        // Invoices and payments carry local dates already.
        var (from, to) = (starts[0], starts[^1].AddDays(-1));
        var invoiced = (await db.Invoices.AsNoTracking()
                .Where(i => i.Status != InvoiceStatus.Void && i.IssueDate >= from && i.IssueDate <= to && (branchId == null || i.BranchId == branchId))
                .GroupBy(i => new { i.IssueDate.Year, i.IssueDate.Month }).Select(g => new { g.Key.Year, g.Key.Month, Sum = g.Sum(i => i.Total) }).ToListAsync(ct))
            .ToDictionary(x => (x.Year, x.Month), x => x.Sum);
        var payments = await db.InvoicePayments.AsNoTracking()
            .Where(p => p.ReceivedOn >= from && p.ReceivedOn <= to && p.Kind != PaymentKind.Adjustment)
            .Where(p => branchId == null || db.Invoices.Any(i => i.Id == p.InvoiceId && i.BranchId == branchId))
            .GroupBy(p => new { p.ReceivedOn.Year, p.ReceivedOn.Month, p.Kind }).Select(g => new { g.Key.Year, g.Key.Month, g.Key.Kind, Sum = g.Sum(p => p.Amount) })
            .ToListAsync(ct);
        decimal Collected(int year, int month) => payments.Where(p => p.Year == year && p.Month == month)
            .Sum(p => p.Kind == PaymentKind.Refund ? -p.Sum : p.Sum);

        var rows = Enumerable.Range(0, months).Select(i =>
        {
            var m = starts[i];
            var tries = attempts.GetValueOrDefault(i);
            var measured = sla.TryGetValue(i, out var s) ? s : (Measured: 0, OnTime: 0);
            return new MonthlyTrendDto(m.Year, m.Month, booked.GetValueOrDefault(i), delivered.GetValueOrDefault(i), tries,
                tries == 0 ? null : Math.Round(100d * successes.GetValueOrDefault(i) / tries, 1),
                measured.Measured, measured.Measured == 0 ? null : Math.Round(100d * measured.OnTime / measured.Measured, 1),
                invoiced.GetValueOrDefault((m.Year, m.Month)), Collected(m.Year, m.Month));
        }).ToList();

        var branchName = branchId is null ? null : await db.Branches.Where(b => b.Id == branchId).Select(b => b.Name).SingleOrDefaultAsync(ct);
        return new MonthlyTrendsDto(clock.ZoneLabel, branchName, clock.UtcNow, rows);
    }

    /// <summary>
    /// "Delivered on or before the expected date, in business-local time" as a translatable predicate:
    /// CAST(DATEADD(minute, offset, DeliveredUtc) AS date) &lt;= ExpectedDeliveryDate, where offset is a CASE over the
    /// zone's offset segments for deliveries in [startUtc, endUtc).
    /// </summary>
    public static Expression<Func<Shipment, bool>> OnTime(TimeZoneInfo zone, DateTime startUtc, DateTime endUtc)
    {
        var segments = OffsetSegments(zone, startUtc, endUtc);
        var x = Expression.Parameter(typeof(Shipment), "x");
        var delivered = Expression.Property(Expression.Property(x, nameof(Shipment.DeliveredUtc)), nameof(Nullable<DateTime>.Value));
        Expression offset = Expression.Constant(segments[^1].OffsetMinutes);
        for (var i = segments.Count - 1; i >= 1; i--)
            offset = Expression.Condition(Expression.LessThan(delivered, Expression.Constant(segments[i].FromUtc)), Expression.Constant(segments[i - 1].OffsetMinutes), offset);
        var local = Expression.Call(delivered, typeof(DateTime).GetMethod(nameof(DateTime.AddMinutes), [typeof(double)])!, offset);
        var localDate = Expression.Call(typeof(DateOnly).GetMethod(nameof(DateOnly.FromDateTime), [typeof(DateTime)])!, local);
        var expected = Expression.Property(x, nameof(Shipment.ExpectedDeliveryDate));
        return Expression.Lambda<Func<Shipment, bool>>(Expression.LessThanOrEqual(Expression.Convert(localDate, typeof(DateOnly?)), expected), x);
    }

    /// <summary>Where the zone's UTC offset changes between the two instants: (from, offset) pairs, the first starting at <paramref name="startUtc"/>.</summary>
    public static List<(DateTime FromUtc, double OffsetMinutes)> OffsetSegments(TimeZoneInfo zone, DateTime startUtc, DateTime endUtc)
    {
        static double Offset(TimeZoneInfo z, DateTime utc) => z.GetUtcOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).TotalMinutes;
        var segments = new List<(DateTime, double)> { (startUtc, Offset(zone, startUtc)) };
        for (var day = startUtc; day < endUtc; day = day.AddDays(1))
        {
            var next = day.AddDays(1) < endUtc ? day.AddDays(1) : endUtc;
            if (Offset(zone, next) == Offset(zone, day)) continue;
            // Narrow the change down to the minute.
            var (lo, hi) = (day, next);
            while ((hi - lo).TotalMinutes > 1)
            {
                var mid = lo.AddMinutes(Math.Floor((hi - lo).TotalMinutes / 2));
                if (Offset(zone, mid) == Offset(zone, lo)) lo = mid; else hi = mid;
            }
            segments.Add((hi, Offset(zone, hi)));
        }
        return segments;
    }

    private static int IndexOf(DateOnly date, DateOnly[] starts)
    {
        for (var i = 0; i < starts.Length - 1; i++) if (date >= starts[i] && date < starts[i + 1]) return i;
        return -1;
    }

    /// <summary>Counts rows per month: GROUP BY (CASE WHEN t &gt;= b1 THEN 1 ELSE 0 END + …), i.e. the number of month starts passed.</summary>
    private static async Task<Dictionary<int, int>> CountByMonthAsync<T>(IQueryable<T> rows, Expression<Func<T, DateTime>> when, DateTime[] bounds, CancellationToken ct)
    {
        var parameter = when.Parameters[0];
        Expression index = Expression.Constant(0);
        for (var i = 1; i < bounds.Length - 1; i++)
            index = Expression.Add(index, Expression.Condition(
                Expression.GreaterThanOrEqual(when.Body, Expression.Constant(bounds[i])), Expression.Constant(1), Expression.Constant(0)));
        var key = Expression.Lambda<Func<T, int>>(index, parameter);
        var counts = await rows.GroupBy(key).Select(g => new { Month = g.Key, Count = g.Count() }).ToListAsync(ct);
        return counts.ToDictionary(x => x.Month, x => x.Count);
    }
}
