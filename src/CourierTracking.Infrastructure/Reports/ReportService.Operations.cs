using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using C = CourierTracking.Contracts.Api.ReportColumnTypes;

namespace CourierTracking.Infrastructure.Reports;

public sealed partial class ReportService
{
    private async Task<ReportTable> DailyBookingsAsync(ReportRequest r, CancellationToken ct)
    {
        var range = r.Range!;
        var q = BookedIn(r);
        var day = ReportExpressions.LocalDay<Shipment>(x => x.BookedUtc, clock.Zone, range.StartUtc, range.EndUtc);
        var days = await q.GroupBy(day).Select(g => new
        {
            Day = g.Key,
            Bookings = g.Count(),
            Packages = g.Sum(x => x.Package.Count),
            Weight = g.Sum(x => x.Package.ChargeableWeightKg),
            Prepaid = g.Count(x => x.PaymentMode == PaymentMode.Prepaid),
            Cod = g.Count(x => x.PaymentMode == PaymentMode.CashOnDelivery),
            ToPay = g.Count(x => x.PaymentMode == PaymentMode.ToPay),
            CodValue = g.Sum(x => x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m),
            Cancelled = g.Count(x => x.Status == ShipmentStatus.Cancelled),
        }).ToDictionaryAsync(x => DateOnly.FromDateTime(x.Day), ct);

        var chargeRows = q.Join(db.ShipmentCharges, s => s.Id, c => c.ShipmentId, (s, c) => new { s.BookedUtc, c.Total });
        var chargeDay = ReportExpressions.LocalDay(Typed(chargeRows, x => x.BookedUtc), clock.Zone, range.StartUtc, range.EndUtc);
        var charges = await chargeRows.GroupBy(chargeDay).Select(g => new { Day = g.Key, Total = g.Sum(x => x.Total) })
            .ToDictionaryAsync(x => DateOnly.FromDateTime(x.Day), x => x.Total, ct);

        var t = new ReportTable()
            .Column("date", "Date", C.Date).Column("bookings", "Bookings", C.Integer).Column("packages", "Packages", C.Integer)
            .Column("weight", "Chargeable weight (kg)", C.Decimal).Column("prepaid", "Prepaid", C.Integer).Column("cod", "COD", C.Integer)
            .Column("toPay", "To pay", C.Integer).Column("codValue", "COD value", C.Money).Column("charges", "Charges incl. tax", C.Money)
            .Column("cancelled", "Cancelled", C.Integer);
        foreach (var d in range.Days())
        {
            var x = days.GetValueOrDefault(d);
            t.Row(ReportCell.Date(d), ReportCell.Integer(x?.Bookings ?? 0), ReportCell.Integer(x?.Packages ?? 0), ReportCell.Decimal(x?.Weight ?? 0),
                ReportCell.Integer(x?.Prepaid ?? 0), ReportCell.Integer(x?.Cod ?? 0), ReportCell.Integer(x?.ToPay ?? 0), ReportCell.Money(x?.CodValue ?? 0),
                ReportCell.Money(charges.GetValueOrDefault(d)), ReportCell.Integer(x?.Cancelled ?? 0));
        }
        var all = days.Values.ToList();
        var bookings = all.Sum(x => x.Bookings);
        var totalCharges = charges.Values.Sum();
        t.Total("Total", ReportCell.Integer(bookings), ReportCell.Integer(all.Sum(x => x.Packages)), ReportCell.Decimal(all.Sum(x => x.Weight)),
            ReportCell.Integer(all.Sum(x => x.Prepaid)), ReportCell.Integer(all.Sum(x => x.Cod)), ReportCell.Integer(all.Sum(x => x.ToPay)),
            ReportCell.Money(all.Sum(x => x.CodValue)), ReportCell.Money(totalCharges), ReportCell.Integer(all.Sum(x => x.Cancelled)));
        var dayCount = range.To.DayNumber - range.From.DayNumber + 1;
        t.Stat("Bookings", ReportCell.Integer(bookings))
         .Stat("Average per day", ReportCell.Decimal((double?)bookings / dayCount), C.Decimal)
         .Stat("COD value", ReportCell.Money(all.Sum(x => x.CodValue)), C.Money)
         .Stat("Charges incl. tax", ReportCell.Money(totalCharges), C.Money);
        t.Note = "Days are business-local. Charges are each shipment's priced total including tax; shipments not yet priced count as zero.";
        return t;
    }

    /// <summary>Lets a lambda over an anonymous element type be written where the type cannot be named.</summary>
    private static System.Linq.Expressions.Expression<Func<T, DateTime>> Typed<T>(IQueryable<T> _, System.Linq.Expressions.Expression<Func<T, DateTime>> e) => e;

    private static readonly ShipmentStatus[] StatusOrder = [.. ReportCatalog.OpenStatuses, ShipmentStatus.Delivered, ShipmentStatus.Returned, ShipmentStatus.Cancelled];

    private async Task<ReportTable> ShipmentStatusAsync(ReportRequest r, CancellationToken ct)
    {
        var groups = await BookedIn(r).GroupBy(x => x.Status).Select(g => new
        {
            Status = g.Key, Count = g.Count(), Oldest = g.Min(x => x.BookedUtc),
            CodValue = g.Sum(x => x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m),
        }).ToDictionaryAsync(x => x.Status, ct);
        var total = groups.Values.Sum(x => x.Count);

        var t = new ReportTable()
            .Column("status", "Status").Column("shipments", "Shipments", C.Integer).Column("share", "Share", C.Percent)
            .Column("codValue", "COD value", C.Money).Column("oldest", "Oldest booking", C.DateTime);
        foreach (var status in StatusOrder.Where(groups.ContainsKey))
        {
            var g = groups[status];
            t.Row(ReportLabels.Status(status), ReportCell.Integer(g.Count), ReportCell.Percent(g.Count, total), ReportCell.Money(g.CodValue),
                ReportCell.LocalDateTime(g.Oldest, clock));
        }
        t.Total("Total", ReportCell.Integer(total), total == 0 ? null : "100.0", ReportCell.Money(groups.Values.Sum(x => x.CodValue)), null);
        int Count(params ShipmentStatus[] s) => s.Sum(x => groups.GetValueOrDefault(x)?.Count ?? 0);
        t.Stat("Booked", ReportCell.Integer(total))
         .Stat("Delivered", ReportCell.Integer(Count(ShipmentStatus.Delivered)))
         .Stat("Still open", ReportCell.Integer(Count([.. ReportCatalog.OpenStatuses])))
         .Stat("Returned", ReportCell.Integer(Count(ShipmentStatus.Returned)))
         .Stat("Cancelled", ReportCell.Integer(Count(ShipmentStatus.Cancelled)));
        t.Note = "Each shipment booked in the period is counted once, under the status it has now.";
        return t;
    }

    private async Task<ReportTable> OpenShipmentsAsync(ReportRequest r, bool delayedOnly, CancellationToken ct)
    {
        var today = clock.Today;
        var branch = r.BranchId;
        var holds = ShipmentLifecycle.HoldStatuses.ToArray();
        var q = db.Shipments.AsNoTracking().Where(ShipmentQueries.Active());
        if (delayedOnly) q = q.Where(x => x.ExpectedDeliveryDate < today);
        if (branch is not null) q = q.Where(x => x.BranchId == branch || x.HandlingBranchId == branch);
        if (r.Status is { } status) q = q.Where(x => x.Status == status);
        if (r.ServiceType is { } service) q = q.Where(x => x.ServiceType == service);
        if (r.PaymentMode is { } payment) q = q.Where(x => x.PaymentMode == payment);
        q = SearchShipments(q, r.Search);

        var totals = await q.GroupBy(_ => 1).Select(g => new
        {
            Count = g.Count(),
            Overdue = g.Count(x => x.ExpectedDeliveryDate < today),
            OutForDelivery = g.Count(x => x.Status == ShipmentStatus.OutForDelivery),
            Exceptions = g.Count(x => holds.Contains(x.Status)),
            Cod = g.Sum(x => x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m),
        }).SingleOrDefaultAsync(ct);

        var ordered = delayedOnly
            ? q.OrderBy(x => x.ExpectedDeliveryDate).ThenBy(x => x.BookedUtc).ThenBy(x => x.Id)
            : q.OrderBy(x => x.ExpectedDeliveryDate == null).ThenBy(x => x.ExpectedDeliveryDate).ThenBy(x => x.BookedUtc).ThenBy(x => x.Id);
        var rows = await ordered.Skip(Skip(r)).Take(r.PageSize).Select(x => new
        {
            x.TrackingNumber, x.BookedUtc, x.OriginCity, x.DestinationCity, x.ServiceType, x.Status, x.ExpectedDeliveryDate,
            Cod = x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m,
            Failed = x.DeliveryAttempts.Count(a => a.Outcome == AttemptOutcome.Failed),
            Agent = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.DeliveryAgent!.DisplayName).FirstOrDefault(),
            Holding = db.Branches.Where(b => b.Id == x.HandlingBranchId).Select(b => b.Name).FirstOrDefault(),
        }).ToListAsync(ct);

        var t = new ReportTable()
            .Column("trackingNumber", "Tracking no.").Column("booked", "Booked", C.DateTime).Column("origin", "Origin").Column("destination", "Destination")
            .Column("service", "Service").Column("status", "Status").Column("expected", "Expected", C.Date);
        if (delayedOnly) t.Column("daysLate", "Days late", C.Integer).Column("holding", "Held at");
        else t.Column("daysOpen", "Days open", C.Integer).Column("daysOverdue", "Days overdue", C.Integer);
        t.Column("attempts", "Failed attempts", C.Integer).Column("agent", "Delivery agent").Column("cod", "COD", C.Money);

        foreach (var x in rows)
        {
            var late = x.ExpectedDeliveryDate is { } e && e < today ? today.DayNumber - e.DayNumber : (int?)null;
            var first = new[] { x.TrackingNumber, ReportCell.LocalDateTime(x.BookedUtc, clock), x.OriginCity, x.DestinationCity, ReportLabels.Service(x.ServiceType),
                ReportLabels.Status(x.Status), ReportCell.Date(x.ExpectedDeliveryDate) };
            string?[] middle = delayedOnly
                ? [late is { } l ? ReportCell.Integer(l) : null, x.Holding ?? "—"]
                : [ReportCell.Integer(today.DayNumber - clock.LocalDate(x.BookedUtc).DayNumber), late is { } o ? ReportCell.Integer(o) : null];
            t.Row([.. first, .. middle, ReportCell.Integer(x.Failed), x.Agent ?? "—", ReportCell.Money(x.Cod)]);
        }
        t.TotalRowCount = totals?.Count ?? 0;
        var cells = new string?[t.Columns.Count];
        cells[0] = $"Total ({t.TotalRowCount.Value.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)})";
        cells[^1] = ReportCell.Money(totals?.Cod ?? 0);
        t.Total(cells);
        t.Stat(delayedOnly ? "Delayed shipments" : "Open shipments", ReportCell.Integer(totals?.Count ?? 0))
         .Stat("Past expected date", ReportCell.Integer(totals?.Overdue ?? 0))
         .Stat("Out for delivery", ReportCell.Integer(totals?.OutForDelivery ?? 0))
         .Stat("On hold or exception", ReportCell.Integer(totals?.Exceptions ?? 0))
         .Stat("COD to collect", ReportCell.Money(totals?.Cod ?? 0), C.Money);
        t.Note = delayedOnly
            ? "Open shipments whose expected delivery date is before today (business time zone)."
            : "Open means not delivered, cancelled or returned. Shipments without an expected date are listed last.";
        return t;
    }

    private async Task<ReportTable> ReturnsAsync(ReportRequest r, CancellationToken ct)
    {
        var (start, end, branch) = (r.StartUtc, r.EndUtc, r.BranchId);
        var q = db.Shipments.AsNoTracking().Where(x => x.ReturnInitiatedUtc >= start && x.ReturnInitiatedUtc < end);
        if (branch is not null) q = q.Where(x => x.BranchId == branch || x.HandlingBranchId == branch);
        if (r.Status is { } status) q = q.Where(x => x.Status == status);
        if (r.ReturnReason is { } reason) q = q.Where(x => x.ReturnReason == reason);
        q = SearchShipments(q, r.Search);

        var reasons = await q.GroupBy(x => x.ReturnReason).Select(g => new { Reason = g.Key, Count = g.Count(), Completed = g.Count(x => x.Status == ShipmentStatus.Returned) })
            .ToListAsync(ct);
        var rows = await q.OrderByDescending(x => x.ReturnInitiatedUtc).ThenBy(x => x.Id).Skip(Skip(r)).Take(r.PageSize).Select(x => new
        {
            x.TrackingNumber, x.BookedUtc, x.OriginCity, x.DestinationCity, x.ReturnReason, x.ReturnInitiatedUtc, x.ReturnedUtc, x.Status, x.ReturnReceivedBy,
        }).ToListAsync(ct);

        var t = new ReportTable()
            .Column("trackingNumber", "Tracking no.").Column("booked", "Booked", C.Date).Column("origin", "Origin").Column("destination", "Destination")
            .Column("reason", "Reason").Column("started", "Return started", C.DateTime).Column("returned", "Returned", C.DateTime)
            .Column("days", "Days", C.Integer).Column("status", "Status").Column("receivedBy", "Received by");
        var now = clock.UtcNow;
        foreach (var x in rows)
        {
            var days = (int)Math.Floor(((x.ReturnedUtc ?? now) - x.ReturnInitiatedUtc!.Value).TotalDays);
            t.Row(x.TrackingNumber, ReportCell.Date(clock.LocalDate(x.BookedUtc)), x.OriginCity, x.DestinationCity,
                x.ReturnReason is { } rr ? ReportLabels.Return(rr) : "—", ReportCell.LocalDateTime(x.ReturnInitiatedUtc, clock),
                ReportCell.LocalDateTime(x.ReturnedUtc, clock), ReportCell.Integer(days), ReportLabels.Status(x.Status), x.ReturnReceivedBy);
        }
        var count = reasons.Sum(x => x.Count);
        var completed = reasons.Sum(x => x.Completed);
        t.TotalRowCount = count;
        t.Total($"Total ({count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)})", null, null, null, null, null, null, null, null, null);
        t.Stat("Returns started", ReportCell.Integer(count))
         .Stat("Back with sender", ReportCell.Integer(completed))
         .Stat("Still on the way back", ReportCell.Integer(count - completed));
        if (reasons.OrderByDescending(x => x.Count).FirstOrDefault() is { Reason: { } top } topRow)
            t.Stat("Most common reason", $"{ReportLabels.Return(top)} ({topRow.Count.ToString("N0", System.Globalization.CultureInfo.InvariantCulture)})", C.Text);
        t.Note = "Days counts from the start of the return to its completion, or to now while it is still on the way back.";
        return t;
    }
}
