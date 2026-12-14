using System.Globalization;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;
using C = CourierTracking.Contracts.Api.ReportColumnTypes;

namespace CourierTracking.Infrastructure.Reports;

public sealed partial class ReportService
{
    private IQueryable<Invoice> InvoicesIn(ReportRequest r, bool includeVoid)
    {
        var range = r.Range!;
        var (from, to, branch) = (range.From, range.To, r.BranchId);
        var q = db.Invoices.AsNoTracking().Where(i => i.IssueDate >= from && i.IssueDate <= to);
        if (!includeVoid) q = q.Where(i => i.Status != InvoiceStatus.Void);
        if (branch is not null) q = q.Where(i => i.BranchId == branch);
        return q;
    }

    private sealed record RevenueRow(int Invoices, decimal Taxable, decimal Tax, decimal Total, decimal Paid, decimal Refunded, decimal Adjusted)
    {
        public decimal Outstanding => Total - Adjusted - (Paid - Refunded);
        public static readonly RevenueRow Zero = new(0, 0, 0, 0, 0, 0, 0);
        public static RevenueRow Sum(IEnumerable<RevenueRow> rows)
        {
            var list = rows.ToList();
            return new(list.Sum(x => x.Invoices), list.Sum(x => x.Taxable), list.Sum(x => x.Tax), list.Sum(x => x.Total),
                list.Sum(x => x.Paid), list.Sum(x => x.Refunded), list.Sum(x => x.Adjusted));
        }
    }

    private async Task<ReportTable> RevenueAsync(ReportRequest r, CancellationToken ct)
    {
        var range = r.Range!;
        var q = InvoicesIn(r, includeVoid: false);
        var t = new ReportTable();
        List<(string? Label, RevenueRow Row)> rows;
        switch (r.GroupBy)
        {
            case ReportCatalog.GroupByMonth:
                t.Column("month", "Month");
                var months = await q.GroupBy(i => new { i.IssueDate.Year, i.IssueDate.Month }).Select(g => new
                {
                    g.Key.Year, g.Key.Month, Row = new RevenueRow(g.Count(), g.Sum(i => i.TaxableAmount), g.Sum(i => i.Cgst + i.Sgst + i.Igst), g.Sum(i => i.Total),
                        g.Sum(i => i.AmountPaid), g.Sum(i => i.AmountRefunded), g.Sum(i => i.AmountAdjusted)),
                }).ToListAsync(ct);
                rows = [];
                for (var m = new DateOnly(range.From.Year, range.From.Month, 1); m <= range.To; m = m.AddMonths(1))
                    rows.Add((m.ToString("MMM yyyy", CultureInfo.InvariantCulture), months.FirstOrDefault(x => x.Year == m.Year && x.Month == m.Month)?.Row ?? RevenueRow.Zero));
                break;
            case ReportCatalog.GroupByBranch:
                t.Column("branch", "Branch");
                var names = await BranchNamesAsync(ct);
                var branches = await q.GroupBy(i => i.BranchId).Select(g => new
                {
                    g.Key, Row = new RevenueRow(g.Count(), g.Sum(i => i.TaxableAmount), g.Sum(i => i.Cgst + i.Sgst + i.Igst), g.Sum(i => i.Total),
                        g.Sum(i => i.AmountPaid), g.Sum(i => i.AmountRefunded), g.Sum(i => i.AmountAdjusted)),
                }).ToListAsync(ct);
                rows = [.. branches.OrderByDescending(x => x.Row.Total).Select(x => ((string?)BranchLabel(names, x.Key), x.Row))];
                break;
            default:
                t.Column("date", "Date", C.Date);
                var days = await q.GroupBy(i => i.IssueDate).Select(g => new
                {
                    Day = g.Key, Row = new RevenueRow(g.Count(), g.Sum(i => i.TaxableAmount), g.Sum(i => i.Cgst + i.Sgst + i.Igst), g.Sum(i => i.Total),
                        g.Sum(i => i.AmountPaid), g.Sum(i => i.AmountRefunded), g.Sum(i => i.AmountAdjusted)),
                }).ToDictionaryAsync(x => x.Day, x => x.Row, ct);
                rows = [.. range.Days().Select(d => (ReportCell.Date(d), days.GetValueOrDefault(d) ?? RevenueRow.Zero))];
                break;
        }
        t.Column("invoices", "Invoices", C.Integer).Column("taxable", "Taxable value", C.Money).Column("tax", "Tax", C.Money).Column("total", "Invoiced", C.Money)
         .Column("received", "Received", C.Money).Column("refunded", "Refunded", C.Money).Column("adjusted", "Adjusted", C.Money).Column("outstanding", "Outstanding", C.Money);
        foreach (var (label, x) in rows) t.Row([label, .. Cells(x)]);
        var all = RevenueRow.Sum(rows.Select(x => x.Row));
        t.Total(["Total", .. Cells(all)]);
        t.Stat("Invoices", ReportCell.Integer(all.Invoices))
         .Stat("Invoiced", ReportCell.Money(all.Total), C.Money)
         .Stat("Received (net of refunds)", ReportCell.Money(all.Paid - all.Refunded), C.Money)
         .Stat("Outstanding", ReportCell.Money(all.Outstanding), C.Money);
        t.Note = "Invoices issued in the period, excluding void invoices. Received, refunded and adjusted are everything recorded against those invoices so far.";
        return t;

        static string?[] Cells(RevenueRow x) =>
        [
            ReportCell.Integer(x.Invoices), ReportCell.Money(x.Taxable), ReportCell.Money(x.Tax), ReportCell.Money(x.Total),
            ReportCell.Money(x.Paid), ReportCell.Money(x.Refunded), ReportCell.Money(x.Adjusted), ReportCell.Money(x.Outstanding),
        ];
    }

    private async Task<ReportTable> CodCollectionsAsync(ReportRequest r, CancellationToken ct)
    {
        var (start, end, branch) = (r.StartUtc, r.EndUtc, r.BranchId);
        var q = from c in db.CodCollections.AsNoTracking()
                join s in db.Shipments.AsNoTracking() on c.ShipmentId equals s.Id
                where c.CollectedUtc >= start && c.CollectedUtc < end
                select new { c, s.TrackingNumber, Agent = db.Users.Where(u => u.Id == c.CollectedByUserId).Select(u => u.DisplayName).FirstOrDefault() };
        if (branch is not null) q = q.Where(x => x.c.BranchId == branch);
        if (r.CodStatus is { } status) q = q.Where(x => x.c.Status == status);
        if (r.Search is { } term) q = q.Where(x => x.TrackingNumber.StartsWith(term.ToUpper()) || (x.Agent != null && x.Agent.Contains(term)));

        var totals = await q.GroupBy(x => x.c.Status).Select(g => new { Status = g.Key, Count = g.Count(), Amount = g.Sum(x => x.c.Amount) }).ToListAsync(ct);
        var rows = await q.OrderByDescending(x => x.c.CollectedUtc).ThenBy(x => x.c.Id).Skip(Skip(r)).Take(r.PageSize).Select(x => new
        {
            x.TrackingNumber, x.c.CollectedUtc, x.Agent, x.c.BranchId, x.c.Amount, x.c.Status, x.c.DepositedUtc, x.c.RemittedUtc, x.c.RemittanceReference,
        }).ToListAsync(ct);
        var names = await BranchNamesAsync(ct);
        var today = clock.Today;

        var t = new ReportTable()
            .Column("trackingNumber", "Tracking no.").Column("collected", "Collected", C.DateTime).Column("agent", "Collected by").Column("branch", "Branch")
            .Column("amount", "Amount", C.Money).Column("status", "Status").Column("daysWithAgent", "Days with agent", C.Integer)
            .Column("handedIn", "Handed in", C.DateTime).Column("remitted", "Remitted", C.DateTime).Column("reference", "Remittance ref.");
        foreach (var x in rows)
        {
            var held = x.Status == CodStatus.Collected ? today.DayNumber - clock.LocalDate(x.CollectedUtc).DayNumber : (int?)null;
            t.Row(x.TrackingNumber, ReportCell.LocalDateTime(x.CollectedUtc, clock), x.Agent ?? "—", BranchLabel(names, x.BranchId), ReportCell.Money(x.Amount),
                ReportLabels.Cod(x.Status), held is { } h ? ReportCell.Integer(h) : null, ReportCell.LocalDateTime(x.DepositedUtc, clock),
                ReportCell.LocalDateTime(x.RemittedUtc, clock), x.RemittanceReference);
        }
        decimal Amount(CodStatus s) => totals.Where(x => x.Status == s).Sum(x => x.Amount);
        var count = totals.Sum(x => x.Count);
        t.TotalRowCount = count;
        t.Total($"Total ({count.ToString("N0", CultureInfo.InvariantCulture)})", null, null, null, ReportCell.Money(totals.Sum(x => x.Amount)), null, null, null, null, null);
        t.Stat("Collected", ReportCell.Money(totals.Sum(x => x.Amount)), C.Money)
         .Stat("With agents", ReportCell.Money(Amount(CodStatus.Collected)), C.Money)
         .Stat("At branches", ReportCell.Money(Amount(CodStatus.Deposited)), C.Money)
         .Stat("Remitted", ReportCell.Money(Amount(CodStatus.Remitted)), C.Money);
        t.Note = "Cash collected on delivery in the period, and where it is now. Days with agent counts business days since collection for cash not yet handed in.";
        return t;
    }

    private async Task<ReportTable> TaxAsync(ReportRequest r, CancellationToken ct)
    {
        var q = InvoicesIn(r, r.IncludeVoid);
        if (r.Search is { } term)
            q = q.Where(i => i.Number.Contains(term) || i.BillTo.Name.Contains(term) || (i.BillTo.Company != null && i.BillTo.Company.Contains(term))
                             || (i.BillTo.TaxId != null && i.BillTo.TaxId.Contains(term)));

        var valid = q.Where(i => i.Status != InvoiceStatus.Void);
        var totals = await valid.GroupBy(_ => 1).Select(g => new
        {
            Count = g.Count(), Taxable = g.Sum(i => i.TaxableAmount), Cgst = g.Sum(i => i.Cgst), Sgst = g.Sum(i => i.Sgst), Igst = g.Sum(i => i.Igst),
            Total = g.Sum(i => i.Total), Intra = g.Count(i => i.IntraState),
        }).SingleOrDefaultAsync(ct);
        var rowCount = await q.CountAsync(ct);
        var rows = await q.OrderBy(i => i.IssueDate).ThenBy(i => i.Number).Skip(Skip(r)).Take(r.PageSize).Select(i => new
        {
            i.Number, i.IssueDate, Customer = i.BillTo.Company ?? i.BillTo.Name, i.BillTo.TaxId, i.BillTo.StateName, i.IntraState,
            i.TaxableAmount, i.Cgst, i.Sgst, i.Igst, i.Total, i.Status,
        }).ToListAsync(ct);

        var t = new ReportTable()
            .Column("invoice", "Invoice no.").Column("date", "Date", C.Date).Column("customer", "Billed to").Column("gstin", "GSTIN")
            .Column("placeOfSupply", "Place of supply").Column("supply", "Supply").Column("taxable", "Taxable value", C.Money)
            .Column("cgst", "CGST", C.Money).Column("sgst", "SGST", C.Money).Column("igst", "IGST", C.Money).Column("total", "Invoice total", C.Money)
            .Column("status", "Status");
        foreach (var i in rows)
            t.Row(i.Number, ReportCell.Date(i.IssueDate), i.Customer, i.TaxId, i.StateName, i.IntraState ? "Intra-state" : "Inter-state",
                ReportCell.Money(i.TaxableAmount), ReportCell.Money(i.Cgst), ReportCell.Money(i.Sgst), ReportCell.Money(i.Igst), ReportCell.Money(i.Total),
                ReportLabels.Invoice(i.Status));
        t.TotalRowCount = rowCount;
        t.Total($"Total ({(totals?.Count ?? 0).ToString("N0", CultureInfo.InvariantCulture)} valid)", null, null, null, null, null,
            ReportCell.Money(totals?.Taxable ?? 0), ReportCell.Money(totals?.Cgst ?? 0), ReportCell.Money(totals?.Sgst ?? 0), ReportCell.Money(totals?.Igst ?? 0),
            ReportCell.Money(totals?.Total ?? 0), null);
        var tax = (totals?.Cgst ?? 0) + (totals?.Sgst ?? 0) + (totals?.Igst ?? 0);
        t.Stat("Invoices", ReportCell.Integer(totals?.Count ?? 0))
         .Stat("Taxable value", ReportCell.Money(totals?.Taxable ?? 0), C.Money)
         .Stat("Total tax", ReportCell.Money(tax), C.Money)
         .Stat("Intra-state / inter-state", $"{totals?.Intra ?? 0} / {(totals?.Count ?? 0) - (totals?.Intra ?? 0)}", C.Text);
        t.Note = r.IncludeVoid
            ? "Void invoices are listed for reference but left out of the totals."
            : "Void invoices are left out. Tax is split as the invoice was issued: CGST and SGST within the seller's state, IGST otherwise.";
        return t;
    }

    private async Task<ReportTable> CustomerShipmentsAsync(ReportRequest r, CancellationToken ct)
    {
        var q = BookedIn(r);
        if (r.Search is { } term)
            q = q.Where(x => x.Sender.Name.Contains(term) || (x.Sender.Company != null && x.Sender.Company.Contains(term)) || x.Sender.Mobile.Contains(term)
                             || (x.CustomerId != null && db.Customers.Any(c => c.Id == x.CustomerId && (c.Name.Contains(term) || c.Code.Contains(term)))));
        // Account bookings group by account; walk-in bookings by the sender's company, or their name when no company was given.
        var keyed = q.Select(x => new
        {
            x.CustomerId,
            Walk = x.CustomerId == null ? (x.Sender.Company != null && x.Sender.Company != "" ? x.Sender.Company : x.Sender.Name) : null,
            x.Status, x.BookedUtc, Cod = x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m, x.Id,
        });
        var grouped = keyed.GroupBy(x => new { x.CustomerId, x.Walk }).Select(g => new
        {
            g.Key.CustomerId, g.Key.Walk, Shipments = g.Count(),
            Delivered = g.Count(x => x.Status == ShipmentStatus.Delivered), Returned = g.Count(x => x.Status == ShipmentStatus.Returned),
            Cancelled = g.Count(x => x.Status == ShipmentStatus.Cancelled), Cod = g.Sum(x => x.Cod), Last = g.Max(x => x.BookedUtc),
        });
        var customers = await grouped.CountAsync(ct);
        var page = await grouped.OrderByDescending(x => x.Shipments).ThenBy(x => x.Walk).ThenBy(x => x.CustomerId).Skip(Skip(r)).Take(r.PageSize).ToListAsync(ct);
        var ids = page.Where(x => x.CustomerId != null).Select(x => x.CustomerId!.Value).ToList();
        var walks = page.Where(x => x.Walk != null).Select(x => x.Walk!).ToList();
        var accounts = await db.Customers.AsNoTracking().Where(c => ids.Contains(c.Id)).ToDictionaryAsync(c => c.Id, c => new { c.Name, c.Code }, ct);
        var charges = await keyed.Where(x => (x.CustomerId != null && ids.Contains(x.CustomerId.Value)) || (x.Walk != null && walks.Contains(x.Walk)))
            .Join(db.ShipmentCharges, x => x.Id, c => c.ShipmentId, (x, c) => new { x.CustomerId, x.Walk, c.Total })
            .GroupBy(x => new { x.CustomerId, x.Walk }).Select(g => new { g.Key.CustomerId, g.Key.Walk, Total = g.Sum(x => x.Total) }).ToListAsync(ct);
        var totals = await q.GroupBy(_ => 1).Select(g => new
        {
            Shipments = g.Count(), Delivered = g.Count(x => x.Status == ShipmentStatus.Delivered), Returned = g.Count(x => x.Status == ShipmentStatus.Returned),
            Cancelled = g.Count(x => x.Status == ShipmentStatus.Cancelled), Cod = g.Sum(x => x.PaymentMode == PaymentMode.CashOnDelivery ? x.CodAmount : 0m),
            OnAccount = g.Count(x => x.CustomerId != null),
        }).SingleOrDefaultAsync(ct);
        var allCharges = await q.Join(db.ShipmentCharges, x => x.Id, c => c.ShipmentId, (x, c) => c.Total).SumAsync(ct);

        var t = new ReportTable()
            .Column("customer", "Customer").Column("account", "Account").Column("shipments", "Shipments", C.Integer).Column("delivered", "Delivered", C.Integer)
            .Column("returned", "Returned", C.Integer).Column("cancelled", "Cancelled", C.Integer).Column("open", "Open", C.Integer)
            .Column("deliveryRate", "Delivered share", C.Percent).Column("cod", "COD value", C.Money).Column("charges", "Charges incl. tax", C.Money)
            .Column("last", "Last booking", C.Date);
        foreach (var x in page)
        {
            var account = x.CustomerId is Guid id ? accounts.GetValueOrDefault(id) : null;
            var charge = charges.Where(c => c.CustomerId == x.CustomerId && c.Walk == x.Walk).Sum(c => c.Total);
            t.Row(account?.Name ?? x.Walk ?? "—", account?.Code ?? "Walk-in", ReportCell.Integer(x.Shipments), ReportCell.Integer(x.Delivered),
                ReportCell.Integer(x.Returned), ReportCell.Integer(x.Cancelled), ReportCell.Integer(x.Shipments - x.Delivered - x.Returned - x.Cancelled),
                ReportCell.Percent(x.Delivered, x.Shipments), ReportCell.Money(x.Cod), ReportCell.Money(charge), ReportCell.Date(clock.LocalDate(x.Last)));
        }
        t.TotalRowCount = customers;
        int s = totals?.Shipments ?? 0, d = totals?.Delivered ?? 0, re = totals?.Returned ?? 0, c = totals?.Cancelled ?? 0;
        t.Total($"Total ({customers.ToString("N0", CultureInfo.InvariantCulture)} customers)", null, ReportCell.Integer(s), ReportCell.Integer(d), ReportCell.Integer(re),
            ReportCell.Integer(c), ReportCell.Integer(s - d - re - c), ReportCell.Percent(d, s), ReportCell.Money(totals?.Cod ?? 0), ReportCell.Money(allCharges), null);
        t.Stat("Customers", ReportCell.Integer(customers))
         .Stat("Shipments", ReportCell.Integer(s))
         .Stat("Booked on accounts", ReportCell.Percent(totals?.OnAccount ?? 0, s), C.Percent)
         .Stat("Charges incl. tax", ReportCell.Money(allCharges), C.Money);
        t.Note = "Bookings made for a customer account are grouped by the account. Walk-in bookings are grouped by the sender's company, or the sender's name when no company was entered.";
        return t;
    }

    /// <summary>
    /// Unpaid invoices as of today, per customer account (or per billed party for walk-in invoices), by days past the due date.
    /// Follows the invoice's branch. Credits (negative balances) reduce the customer's total.
    /// </summary>
    private async Task<ReportTable> OutstandingAsync(ReportRequest r, CancellationToken ct)
    {
        var today = clock.Today;
        var (d30, d60, d90) = (today.AddDays(-30), today.AddDays(-60), today.AddDays(-90));
        var q = db.Invoices.AsNoTracking().Where(i => i.Status != InvoiceStatus.Void && i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded != 0);
        if (r.BranchId is { } branch) q = q.Where(i => i.BranchId == branch);
        if (r.Search is { } term)
            q = q.Where(i => i.BillTo.Name.Contains(term) || (i.BillTo.Company != null && i.BillTo.Company.Contains(term)) || i.Number.Contains(term)
                             || (i.CustomerId != null && db.Customers.Any(c => c.Id == i.CustomerId && (c.Name.Contains(term) || c.Code.Contains(term)))));
        var rows = q.Select(i => new
        {
            i.CustomerId,
            Walk = i.CustomerId == null ? (i.BillTo.Company ?? i.BillTo.Name) : null,
            Balance = i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded,
            i.DueDate,
        });
        var grouped = rows.GroupBy(x => new { x.CustomerId, x.Walk }).Select(g => new
        {
            g.Key.CustomerId, g.Key.Walk,
            Invoices = g.Count(x => x.Balance > 0),
            Current = g.Sum(x => x.DueDate >= today ? x.Balance : 0m),
            Days30 = g.Sum(x => x.DueDate < today && x.DueDate >= d30 ? x.Balance : 0m),
            Days60 = g.Sum(x => x.DueDate < d30 && x.DueDate >= d60 ? x.Balance : 0m),
            Days90 = g.Sum(x => x.DueDate < d60 && x.DueDate >= d90 ? x.Balance : 0m),
            Over90 = g.Sum(x => x.DueDate < d90 ? x.Balance : 0m),
            Total = g.Sum(x => x.Balance),
            OldestDue = g.Where(x => x.Balance > 0).Min(x => (DateOnly?)x.DueDate),
        });
        var count = await grouped.CountAsync(ct);
        var page = await grouped.OrderByDescending(x => x.Over90).ThenByDescending(x => x.Total).ThenBy(x => x.Walk).ThenBy(x => x.CustomerId)
            .Skip(Skip(r)).Take(r.PageSize).ToListAsync(ct);
        var ids = page.Where(x => x.CustomerId != null).Select(x => x.CustomerId!.Value).ToList();
        var accounts = await db.Customers.AsNoTracking().Where(c => ids.Contains(c.Id))
            .ToDictionaryAsync(c => c.Id, c => new { c.Name, c.Code, c.CreditLimit, c.Status }, ct);
        var totals = await rows.GroupBy(_ => 1).Select(g => new
        {
            Current = g.Sum(x => x.DueDate >= today ? x.Balance : 0m),
            Days30 = g.Sum(x => x.DueDate < today && x.DueDate >= d30 ? x.Balance : 0m),
            Days60 = g.Sum(x => x.DueDate < d30 && x.DueDate >= d60 ? x.Balance : 0m),
            Days90 = g.Sum(x => x.DueDate < d60 && x.DueDate >= d90 ? x.Balance : 0m),
            Over90 = g.Sum(x => x.DueDate < d90 ? x.Balance : 0m),
            Total = g.Sum(x => x.Balance),
            Invoices = g.Count(x => x.Balance > 0),
        }).SingleOrDefaultAsync(ct);

        var t = new ReportTable()
            .Column("customer", "Customer").Column("account", "Account").Column("invoices", "Unpaid invoices", C.Integer)
            .Column("current", "Not yet due", C.Money).Column("days30", "1–30 days", C.Money).Column("days60", "31–60 days", C.Money)
            .Column("days90", "61–90 days", C.Money).Column("over90", "Over 90 days", C.Money).Column("total", "Total outstanding", C.Money)
            .Column("creditLimit", "Credit limit", C.Money).Column("oldestDue", "Oldest due date", C.Date);
        foreach (var x in page)
        {
            var account = x.CustomerId is Guid id ? accounts.GetValueOrDefault(id) : null;
            t.Row(account is null ? x.Walk ?? "—" : account.Status == CustomerStatus.Active ? account.Name : $"{account.Name} ({(account.Status == CustomerStatus.OnHold ? "on hold" : "closed")})",
                account?.Code ?? "Walk-in", ReportCell.Integer(x.Invoices), ReportCell.Money(x.Current), ReportCell.Money(x.Days30), ReportCell.Money(x.Days60),
                ReportCell.Money(x.Days90), ReportCell.Money(x.Over90), ReportCell.Money(x.Total),
                account is { CreditLimit: > 0 } ? ReportCell.Money(account.CreditLimit) : null, x.OldestDue is { } due ? ReportCell.Date(due) : null);
        }
        t.TotalRowCount = count;
        t.Total($"Total ({count.ToString("N0", CultureInfo.InvariantCulture)} customers)", null, ReportCell.Integer(totals?.Invoices ?? 0),
            ReportCell.Money(totals?.Current ?? 0), ReportCell.Money(totals?.Days30 ?? 0), ReportCell.Money(totals?.Days60 ?? 0), ReportCell.Money(totals?.Days90 ?? 0),
            ReportCell.Money(totals?.Over90 ?? 0), ReportCell.Money(totals?.Total ?? 0), null, null);
        var overdue = (totals?.Total ?? 0) - (totals?.Current ?? 0);
        t.Stat("Outstanding", ReportCell.Money(totals?.Total ?? 0), C.Money)
         .Stat("Overdue", ReportCell.Money(overdue), C.Money)
         .Stat("Over 90 days", ReportCell.Money(totals?.Over90 ?? 0), C.Money)
         .Stat("Customers owing", ReportCell.Integer(count));
        t.Note = $"As of {today.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}. Ages count days past each invoice's due date. Void invoices are left out; " +
                 "account invoices are grouped by account, walk-in invoices by the billed company or name. Most overdue first.";
        return t;
    }

    private async Task<ReportTable> AuditActivityAsync(ReportRequest r, CancellationToken ct)
    {
        var (start, end) = (r.StartUtc, r.EndUtc);
        var q = db.AuditLogs.AsNoTracking().Where(a => a.OccurredUtc >= start && a.OccurredUtc < end);
        if (r.Search is { } term) q = q.Where(a => a.UserName != null && a.UserName.Contains(term));
        var groups = await q.GroupBy(a => new { a.UserName, a.Category, a.Action }).Select(g => new
        {
            g.Key.UserName, g.Key.Category, g.Key.Action, Count = g.Count(), First = g.Min(a => a.OccurredUtc), Last = g.Max(a => a.OccurredUtc),
        }).ToListAsync(ct);

        var t = new ReportTable()
            .Column("user", "Person").Column("category", "Category").Column("action", "Action").Column("count", "Entries", C.Integer)
            .Column("first", "First", C.DateTime).Column("last", "Last", C.DateTime);
        foreach (var g in groups.OrderByDescending(x => x.Count).ThenBy(x => x.UserName).ThenBy(x => x.Action))
            t.Row(g.UserName ?? "System / anonymous", g.Category, g.Action, ReportCell.Integer(g.Count), ReportCell.LocalDateTime(g.First, clock), ReportCell.LocalDateTime(g.Last, clock));
        var total = groups.Sum(x => x.Count);
        t.Total("Total", null, null, ReportCell.Integer(total), null, null);
        t.Stat("Entries", ReportCell.Integer(total))
         .Stat("People", ReportCell.Integer(groups.Where(x => x.UserName != null).Select(x => x.UserName).Distinct().Count()))
         .Stat("Security events", ReportCell.Integer(groups.Where(x => x.Category == "Security").Sum(x => x.Count)))
         .Stat("Failed sign-ins", ReportCell.Integer(groups.Where(x => x.Action is "SignInFailed" or "MfaChallengeFailed").Sum(x => x.Count)));
        t.Note = "Counts per person and action. Failed sign-ins for unknown accounts appear under System / anonymous.";
        return t;
    }
}
