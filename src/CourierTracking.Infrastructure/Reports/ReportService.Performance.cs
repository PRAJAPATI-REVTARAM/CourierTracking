using System.Linq.Expressions;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using C = CourierTracking.Contracts.Api.ReportColumnTypes;

namespace CourierTracking.Infrastructure.Reports;

public sealed partial class ReportService
{
    /// <summary>One delivered shipment, flattened so the grouping query aggregates plain columns.</summary>
    private sealed class DeliveryFact<TKey>
    {
        public TKey Key { get; set; } = default!;
        public bool Measured { get; set; }
        public bool OnTime { get; set; }
        public int Minutes { get; set; }
        public int Failed { get; set; }
    }

    private sealed record DeliveryMetrics(int Delivered, int Measured, int OnTime, double? AverageMinutes, int FirstAttempt, int FailedAttempts);

    private async Task<Dictionary<TKey, DeliveryMetrics>> DeliveryMetricsAsync<TKey>(IQueryable<Shipment> delivered, Expression<Func<Shipment, TKey>> key,
        DateTime startUtc, DateTime endUtc, CancellationToken ct) where TKey : notnull
    {
        var onTime = TrendQueries.OnTime(clock.Zone, startUtc, endUtc);
        var fact = ReportExpressions.Inline<Shipment, TKey, bool, DeliveryFact<TKey>>((x, k, inTime) => new DeliveryFact<TKey>
        {
            Key = k,
            Measured = x.ExpectedDeliveryDate != null,
            OnTime = x.ExpectedDeliveryDate != null && inTime,
            Minutes = EF.Functions.DateDiffMinute(x.BookedUtc, x.DeliveredUtc!.Value),
            Failed = x.DeliveryAttempts.Count(a => a.Outcome == AttemptOutcome.Failed),
        }, key, onTime);
        var rows = await delivered.Select(fact).GroupBy(f => f.Key).Select(g => new
        {
            g.Key,
            Delivered = g.Count(),
            Measured = g.Count(f => f.Measured),
            OnTime = g.Count(f => f.OnTime),
            Minutes = g.Average(f => (double)f.Minutes),
            FirstAttempt = g.Count(f => f.Failed == 0),
            Failed = g.Sum(f => f.Failed),
        }).ToListAsync(ct);
        return rows.ToDictionary(x => x.Key, x => new DeliveryMetrics(x.Delivered, x.Measured, x.OnTime, x.Minutes, x.FirstAttempt, x.Failed));
    }

    private async Task<ReportTable> DeliveryPerformanceAsync(ReportRequest r, CancellationToken ct)
    {
        var (start, end, branch) = (r.StartUtc, r.EndUtc, r.BranchId);
        var q = db.Shipments.AsNoTracking().Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end);
        if (branch is not null) q = q.Where(x => x.BranchId == branch);
        if (r.ServiceType is { } service) q = q.Where(x => x.ServiceType == service);

        List<(string Label, DeliveryMetrics M)> groups;
        string label;
        switch (r.GroupBy)
        {
            case ReportCatalog.GroupByDestination:
                label = "Destination city";
                groups = [.. (await DeliveryMetricsAsync(q, x => x.DestinationCity, start, end, ct)).Select(kv => (kv.Key, kv.Value))];
                break;
            case ReportCatalog.GroupByBranch:
                label = "Booking branch";
                var names = await BranchNamesAsync(ct);
                groups = [.. (await DeliveryMetricsAsync(q, x => x.BranchId ?? Guid.Empty, start, end, ct))
                    .Select(kv => (BranchLabel(names, kv.Key == Guid.Empty ? null : kv.Key), kv.Value))];
                break;
            default:
                label = "Service type";
                groups = [.. (await DeliveryMetricsAsync(q, x => x.ServiceType, start, end, ct)).OrderBy(kv => kv.Key).Select(kv => (ReportLabels.Service(kv.Key), kv.Value))];
                break;
        }
        if (r.GroupBy != ReportCatalog.GroupByService) groups = [.. groups.OrderByDescending(g => g.M.Delivered).ThenBy(g => g.Label)];

        var t = new ReportTable()
            .Column("group", label).Column("delivered", "Delivered", C.Integer).Column("onTime", "On time", C.Integer).Column("onTimeRate", "On-time rate", C.Percent)
            .Column("transit", "Avg transit (days)", C.Decimal).Column("firstAttempt", "First attempt", C.Integer).Column("firstAttemptRate", "First-attempt rate", C.Percent)
            .Column("failed", "Failed attempts", C.Integer);
        foreach (var (name, m) in groups) t.Row([name, .. Cells(m)]);
        var all = new DeliveryMetrics(groups.Sum(g => g.M.Delivered), groups.Sum(g => g.M.Measured), groups.Sum(g => g.M.OnTime),
            groups.Sum(g => g.M.Delivered) == 0 ? null : groups.Sum(g => (g.M.AverageMinutes ?? 0) * g.M.Delivered) / groups.Sum(g => g.M.Delivered),
            groups.Sum(g => g.M.FirstAttempt), groups.Sum(g => g.M.FailedAttempts));
        t.Total(["Total", .. Cells(all)]);
        t.Stat("Delivered", ReportCell.Integer(all.Delivered))
         .Stat("On-time rate", ReportCell.Percent(all.OnTime, all.Measured), C.Percent)
         .Stat("Avg transit (days)", ReportCell.Decimal(all.AverageMinutes / 1440d), C.Decimal)
         .Stat("First-attempt rate", ReportCell.Percent(all.FirstAttempt, all.Delivered), C.Percent);
        t.Note = "On time: delivered on or before the expected date (business-local); shipments without an expected date are not measured. " +
                 "Transit: booking to delivery. First attempt: delivered with no failed attempt before.";
        return t;

        static string?[] Cells(DeliveryMetrics m) =>
        [
            ReportCell.Integer(m.Delivered), ReportCell.Integer(m.OnTime), ReportCell.Percent(m.OnTime, m.Measured),
            ReportCell.Decimal(m.AverageMinutes / 1440d), ReportCell.Integer(m.FirstAttempt), ReportCell.Percent(m.FirstAttempt, m.Delivered),
            ReportCell.Integer(m.FailedAttempts),
        ];
    }

    private async Task<ReportTable> BranchPerformanceAsync(ReportRequest r, CancellationToken ct)
    {
        var range = r.Range!;
        var (start, end, branch, today) = (range.StartUtc, range.EndUtc, r.BranchId, clock.Today);
        var shipments = db.Shipments.AsNoTracking();
        if (branch is not null) shipments = shipments.Where(x => x.BranchId == branch);

        var booked = await shipments.Where(x => x.BookedUtc >= start && x.BookedUtc < end).GroupBy(x => x.BranchId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key ?? Guid.Empty, x => x.Count, ct);
        var delivered = await DeliveryMetricsAsync(shipments.Where(x => x.DeliveredUtc >= start && x.DeliveredUtc < end), x => x.BranchId ?? Guid.Empty, start, end, ct);
        var open = await shipments.Where(ShipmentQueries.Active()).GroupBy(x => x.BranchId)
            .Select(g => new { g.Key, Open = g.Count(), Delayed = g.Count(x => x.ExpectedDeliveryDate < today) }).ToDictionaryAsync(x => x.Key ?? Guid.Empty, ct);
        var returns = await shipments.Where(x => x.ReturnInitiatedUtc >= start && x.ReturnInitiatedUtc < end).GroupBy(x => x.BranchId)
            .Select(g => new { g.Key, Count = g.Count() }).ToDictionaryAsync(x => x.Key ?? Guid.Empty, x => x.Count, ct);
        var (from, to) = (range.From, range.To);
        var invoices = db.Invoices.AsNoTracking().Where(i => i.IssueDate >= from && i.IssueDate <= to && i.Status != InvoiceStatus.Void);
        if (branch is not null) invoices = invoices.Where(i => i.BranchId == branch);
        var invoiced = await invoices.GroupBy(i => i.BranchId).Select(g => new { g.Key, Total = g.Sum(i => i.Total) }).ToDictionaryAsync(x => x.Key, x => x.Total, ct);
        var cod = db.CodCollections.AsNoTracking().Where(c => c.CollectedUtc >= start && c.CollectedUtc < end);
        if (branch is not null) cod = cod.Where(c => c.BranchId == branch);
        var collected = await cod.GroupBy(c => c.BranchId).Select(g => new { g.Key, Total = g.Sum(c => c.Amount) }).ToDictionaryAsync(x => x.Key ?? Guid.Empty, x => x.Total, ct);

        var names = await BranchNamesAsync(ct);
        var ids = booked.Keys.Concat(delivered.Keys).Concat(open.Keys).Concat(returns.Keys).Concat(invoiced.Keys).Concat(collected.Keys).ToHashSet();
        // Active branches appear even on a quiet day; a single-branch view shows just that branch.
        if (branch is { } only) ids.Add(only);
        else foreach (var id in await db.Branches.AsNoTracking().Where(b => b.IsActive).Select(b => b.Id).ToListAsync(ct)) ids.Add(id);

        var t = new ReportTable()
            .Column("code", "Code").Column("branch", "Branch").Column("bookings", "Bookings", C.Integer).Column("delivered", "Delivered", C.Integer)
            .Column("onTimeRate", "On-time rate", C.Percent).Column("transit", "Avg transit (days)", C.Decimal).Column("open", "Open now", C.Integer)
            .Column("delayed", "Delayed now", C.Integer).Column("returns", "Returns", C.Integer).Column("invoiced", "Invoiced", C.Money)
            .Column("cod", "COD collected", C.Money);
        var rows = ids.Select(id => new
        {
            Id = id,
            Code = id != Guid.Empty && names.TryGetValue(id, out var n) ? n.Code : "—",
            Name = BranchLabel(names, id == Guid.Empty ? null : id),
            Booked = booked.GetValueOrDefault(id), D = delivered.GetValueOrDefault(id), O = open.GetValueOrDefault(id),
            Returns = returns.GetValueOrDefault(id), Invoiced = invoiced.GetValueOrDefault(id), Cod = collected.GetValueOrDefault(id),
        }).OrderByDescending(x => x.Booked).ThenBy(x => x.Code).ToList();
        foreach (var x in rows)
            t.Row(x.Code, x.Name, ReportCell.Integer(x.Booked), ReportCell.Integer(x.D?.Delivered ?? 0), ReportCell.Percent(x.D?.OnTime ?? 0, x.D?.Measured ?? 0),
                ReportCell.Decimal(x.D?.AverageMinutes / 1440d), ReportCell.Integer(x.O?.Open ?? 0), ReportCell.Integer(x.O?.Delayed ?? 0),
                ReportCell.Integer(x.Returns), ReportCell.Money(x.Invoiced), ReportCell.Money(x.Cod));

        var d = delivered.Values.ToList();
        var deliveredCount = d.Sum(m => m.Delivered);
        var avg = deliveredCount == 0 ? (double?)null : d.Sum(m => (m.AverageMinutes ?? 0) * m.Delivered) / deliveredCount;
        t.Total("", "Total", ReportCell.Integer(booked.Values.Sum()), ReportCell.Integer(deliveredCount), ReportCell.Percent(d.Sum(m => m.OnTime), d.Sum(m => m.Measured)),
            ReportCell.Decimal(avg / 1440d), ReportCell.Integer(open.Values.Sum(o => o.Open)), ReportCell.Integer(open.Values.Sum(o => o.Delayed)),
            ReportCell.Integer(returns.Values.Sum()), ReportCell.Money(invoiced.Values.Sum()), ReportCell.Money(collected.Values.Sum()));
        t.Stat("Branches", ReportCell.Integer(rows.Count))
         .Stat("Bookings", ReportCell.Integer(booked.Values.Sum()))
         .Stat("On-time rate", ReportCell.Percent(d.Sum(m => m.OnTime), d.Sum(m => m.Measured)), C.Percent)
         .Stat("Invoiced", ReportCell.Money(invoiced.Values.Sum()), C.Money);
        t.Note = "Bookings, deliveries, open and delayed shipments and returns count at the booking branch. Invoiced excludes void invoices. " +
                 "Open and delayed are the position now, not at the end of the period.";
        return t;
    }

    private async Task<ReportTable> StaffPerformanceAsync(ReportRequest r, CancellationToken ct)
    {
        var (start, end, branch) = (r.StartUtc, r.EndUtc, r.BranchId);
        var pickups = await db.PickupAttempts.AsNoTracking().Where(a => a.AttemptedUtc >= start && a.AttemptedUtc < end && a.StaffUserId != null)
            .GroupBy(a => a.StaffUserId!).Select(g => new { g.Key, PickedUp = g.Count(a => a.Outcome == PickupOutcome.PickedUp), Failed = g.Count(a => a.Outcome == PickupOutcome.Failed) })
            .ToDictionaryAsync(x => x.Key, ct);
        var deliveries = await db.DeliveryAttempts.AsNoTracking()
            .Where(a => a.CompletedUtc >= start && a.CompletedUtc < end && a.AgentUserId != null && a.Outcome != AttemptOutcome.Pending)
            .GroupBy(a => a.AgentUserId!).Select(g => new { g.Key, Delivered = g.Count(a => a.Outcome == AttemptOutcome.Delivered), Failed = g.Count(a => a.Outcome == AttemptOutcome.Failed) })
            .ToDictionaryAsync(x => x.Key, ct);
        var cod = await db.CodCollections.AsNoTracking().Where(c => c.CollectedUtc >= start && c.CollectedUtc < end && c.CollectedByUserId != null)
            .GroupBy(c => c.CollectedByUserId!).Select(g => new { g.Key, Total = g.Sum(c => c.Amount) }).ToDictionaryAsync(x => x.Key, x => x.Total, ct);

        var roleNames = new[] { StaffRoles.Staff, StaffRoles.DeliveryAgent };
        var roles = await (from ur in db.UserRoles join role in db.Roles on ur.RoleId equals role.Id select new { ur.UserId, role.Name })
            .ToListAsync(ct);
        var roleByUser = roles.GroupBy(x => x.UserId).ToDictionary(g => g.Key, g => g.Select(x => x.Name!).ToList());
        var activeIds = pickups.Keys.Concat(deliveries.Keys).Concat(cod.Keys).ToHashSet();
        var fieldStaff = roles.Where(x => roleNames.Contains(x.Name)).Select(x => x.UserId).ToHashSet();
        var candidateIds = activeIds.Concat(fieldStaff).ToList();

        var users = await db.Users.AsNoTracking().Where(u => candidateIds.Contains(u.Id))
            .Select(u => new { u.Id, u.DisplayName, u.Email, u.BranchId, Locked = u.LockoutEnd != null && u.LockoutEnd > DateTimeOffset.UtcNow })
            .ToListAsync(ct);
        if (branch is not null) users = [.. users.Where(u => u.BranchId == branch)];
        var names = await BranchNamesAsync(ct);

        string MainRole(string id)
        {
            var list = roleByUser.GetValueOrDefault(id) ?? [];
            return list.Contains(StaffRoles.DeliveryAgent) ? StaffRoles.DeliveryAgent : list.Contains(StaffRoles.Staff) ? StaffRoles.Staff : list.FirstOrDefault() ?? "";
        }

        var rows = users.Select(u => new
        {
            u.Id, Name = string.IsNullOrWhiteSpace(u.DisplayName) ? u.Email ?? u.Id : u.DisplayName, Role = MainRole(u.Id), Branch = BranchLabel(names, u.BranchId),
            P = pickups.GetValueOrDefault(u.Id), D = deliveries.GetValueOrDefault(u.Id), Cod = cod.GetValueOrDefault(u.Id), Active = activeIds.Contains(u.Id), u.Locked,
        })
        // Locked accounts with nothing to show are left out; anyone with activity in the period stays.
        .Where(x => x.Active || !x.Locked)
        .Where(x => r.Role switch
        {
            ReportCatalog.RolePickup => x.Role == StaffRoles.Staff || x.P is not null,
            ReportCatalog.RoleDelivery => x.Role == StaffRoles.DeliveryAgent || x.D is not null || x.Cod > 0,
            _ => true,
        })
        .OrderByDescending(x => (x.D?.Delivered ?? 0) + (x.P?.PickedUp ?? 0)).ThenBy(x => x.Name).ToList();

        var t = new ReportTable()
            .Column("name", "Name").Column("role", "Role").Column("branch", "Branch")
            .Column("pickups", "Pickups", C.Integer).Column("pickupFailed", "Pickup failures", C.Integer).Column("pickupRate", "Pickup success", C.Percent)
            .Column("delivered", "Delivered", C.Integer).Column("deliveryFailed", "Failed deliveries", C.Integer).Column("deliveryRate", "Delivery success", C.Percent)
            .Column("cod", "COD collected", C.Money);
        foreach (var x in rows)
        {
            int pu = x.P?.PickedUp ?? 0, pf = x.P?.Failed ?? 0, dd = x.D?.Delivered ?? 0, df = x.D?.Failed ?? 0;
            t.Row(x.Name, ReportLabels.Role(x.Role), x.Branch, ReportCell.Integer(pu), ReportCell.Integer(pf), ReportCell.Percent(pu, pu + pf),
                ReportCell.Integer(dd), ReportCell.Integer(df), ReportCell.Percent(dd, dd + df), ReportCell.Money(x.Cod));
        }
        int tpu = rows.Sum(x => x.P?.PickedUp ?? 0), tpf = rows.Sum(x => x.P?.Failed ?? 0), tdd = rows.Sum(x => x.D?.Delivered ?? 0), tdf = rows.Sum(x => x.D?.Failed ?? 0);
        t.Total("Total", null, null, ReportCell.Integer(tpu), ReportCell.Integer(tpf), ReportCell.Percent(tpu, tpu + tpf),
            ReportCell.Integer(tdd), ReportCell.Integer(tdf), ReportCell.Percent(tdd, tdd + tdf), ReportCell.Money(rows.Sum(x => x.Cod)));
        t.Stat("People", ReportCell.Integer(rows.Count))
         .Stat("Pickups", ReportCell.Integer(tpu))
         .Stat("Deliveries", ReportCell.Integer(tdd))
         .Stat("Delivery success", ReportCell.Percent(tdd, tdd + tdf), C.Percent);
        t.Note = "Pickups by attempt time; deliveries by when the attempt was completed; COD by collection time. " +
                 "Field staff with no activity in the period are listed with zeros; people appear under their own branch.";
        return t;
    }
}
