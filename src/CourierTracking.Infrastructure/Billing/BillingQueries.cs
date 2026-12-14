using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Billing;

/// <summary>Read models for billing: invoice lists and details, uninvoiced shipments, shipment charges, exports and dashboard figures.</summary>
public sealed class BillingQueries(AppDbContext db, OperationsClock clock)
{
    public const int MaxPageSize = 100;

    public async Task<PagedResult<InvoiceListItemDto>> ListAsync(OperatorScope scope, string? status, string? q, DateOnly? from, DateOnly? to,
        Guid? branchId, int page, int pageSize, CancellationToken ct, Guid? customerId = null)
    {
        (page, pageSize) = (Math.Max(1, page), Math.Clamp(pageSize, 1, MaxPageSize));
        var query = Filter(scope, status, q, from, to, branchId);
        if (customerId is { } account) query = query.Where(i => i.CustomerId == account);
        var total = await query.CountAsync(ct);
        var today = clock.Today;
        var items = await Project(query.OrderByDescending(i => i.IssueDate).ThenByDescending(i => i.Number), today)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<InvoiceListItemDto>(total, page, pageSize, items);
    }

    public async Task<byte[]> ExportCsvAsync(OperatorScope scope, string? status, string? q, DateOnly? from, DateOnly? to, Guid? branchId, CancellationToken ct)
    {
        var rows = await Filter(scope, status, q, from, to, branchId).OrderBy(i => i.IssueDate).ThenBy(i => i.Number).Take(10_000)
            .Select(i => new
            {
                i.Number, i.IssueDate, i.DueDate, Branch = db.Branches.Where(b => b.Id == i.BranchId).Select(b => b.Code).FirstOrDefault(),
                i.BillTo.Name, i.BillTo.Company, i.BillTo.TaxId, i.BillTo.StateName, i.TaxName, i.TaxableAmount, i.Cgst, i.Sgst, i.Igst, i.Total,
                i.AmountPaid, i.AmountRefunded, i.AmountAdjusted, i.Status, Shipments = i.Items.Count,
            }).ToListAsync(ct);
        var csv = new CsvBuilder().Row("Invoice", "Issue date", "Due date", "Branch", "Customer", "Company", "Customer tax id", "Place of supply",
            "Tax", "Taxable", "CGST", "SGST", "IGST", "Total", "Paid", "Refunded", "Adjusted", "Balance", "Status", "Shipments");
        foreach (var r in rows)
            csv.Text(r.Number).Date(r.IssueDate).Date(r.DueDate).Text(r.Branch).Text(r.Name).Text(r.Company).Text(r.TaxId).Text(r.StateName).Text(r.TaxName)
               .Number(r.TaxableAmount).Number(r.Cgst).Number(r.Sgst).Number(r.Igst).Number(r.Total).Number(r.AmountPaid).Number(r.AmountRefunded)
               .Number(r.AmountAdjusted).Number(r.Status == InvoiceStatus.Void ? 0m : r.Total - r.AmountAdjusted - r.AmountPaid + r.AmountRefunded)
               .Text(r.Status.ToString()).Number(r.Shipments).EndRow();
        return csv.ToUtf8WithBom();
    }

    public async Task<InvoiceDetailsDto> GetAsync(Guid id, OperatorScope scope, CancellationToken ct)
    {
        var i = await db.Invoices.AsNoTracking().Include(x => x.Items).Include(x => x.Payments).AsSplitQuery()
            .SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw new KeyNotFoundException("Invoice not found.");
        if (!scope.CanBillBranch(i.BranchId)) throw new KeyNotFoundException("Invoice not found.");
        var branch = await db.Branches.AsNoTracking().Where(b => b.Id == i.BranchId).Select(b => new { b.Code, b.Name }).SingleAsync(ct);
        var userIds = i.Payments.Select(p => p.RecordedByUserId).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var footer = await db.BillingSettings.AsNoTracking().Select(s => s.InvoiceFooter).SingleOrDefaultAsync(ct);
        var open = i.Status != InvoiceStatus.Void;
        var held = i.AmountPaid - i.AmountRefunded;
        return new InvoiceDetailsDto(i.Id, i.Number, i.BranchId, branch.Code, branch.Name, i.IssuedUtc, i.IssueDate, i.DueDate, i.BillToParty.ToString(),
            new BillingPartyDto(i.BillTo.Name, i.BillTo.Company, i.BillTo.Address, i.BillTo.Mobile, i.BillTo.Email, i.BillTo.TaxId, i.BillTo.StateName),
            i.IntraState, i.TaxName, i.TaxableAmount, i.Cgst, i.Sgst, i.Igst, i.Total, i.AmountPaid, i.AmountRefunded, i.AmountAdjusted,
            open ? i.Balance : 0m, i.Status.ToString(), open && i.Balance > 0 && i.DueDate < clock.Today, i.Notes, i.VoidReason, i.VoidedUtc,
            new SellerDto(i.SellerName, i.SellerTaxId, i.SellerAddress, i.SellerStateName, footer),
            i.Items.OrderBy(x => x.TrackingNumber).Select(x => new InvoiceLineDto(x.ShipmentId, x.TrackingNumber, x.Description, x.Freight, x.FuelSurcharge,
                x.CodFee, x.AdditionalCharges, x.Discount, x.TaxableAmount, x.TaxRatePercent, x.Cgst, x.Sgst, x.Igst, x.Total)).ToList(),
            i.Payments.OrderBy(p => p.RecordedUtc).Select(p => new InvoicePaymentDto(p.Id, p.Kind.ToString(), p.Method?.ToString(), p.Amount, p.Reference,
                p.ReceivedOn, p.Notes, names.GetValueOrDefault(p.RecordedByUserId) ?? "Unknown user", p.RecordedUtc)).ToList(),
            CanRecordPayment: open && i.Balance > 0, CanRefund: open && held > 0 && scope.CanApproveBilling(),
            CanVoid: open && held == 0 && scope.CanApproveBilling(), BillingText.Version(i.RowVersion),
            Customer: i.CustomerId is Guid customerId
                ? await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => new CustomerSummaryDto(c.Id, c.Code, c.Name, c.Status.ToString())).SingleOrDefaultAsync(ct)
                : null);
    }

    /// <summary>Priced shipments of the caller's branch that are not on an active invoice (cancelled shipments excluded).</summary>
    public async Task<List<UninvoicedShipmentDto>> UninvoicedAsync(OperatorScope scope, string? q, Guid? branchId, CancellationToken ct, Guid? customerId = null)
    {
        var branch = scope.IsAdmin ? branchId : scope.BranchId;
        var query = from c in db.ShipmentCharges.AsNoTracking()
                    join s in db.Shipments.AsNoTracking() on c.ShipmentId equals s.Id
                    where c.InvoiceId == null && s.Status != ShipmentStatus.Cancelled && s.BranchId != null && (branch == null || s.BranchId == branch)
                    select new { c, s };
        if (customerId is { } account) query = query.Where(x => x.s.CustomerId == account && x.s.PaymentMode != PaymentMode.ToPay);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(x => x.s.TrackingNumber.Contains(term) || x.s.Sender.Name.Contains(term) || x.s.Receiver.Name.Contains(term) ||
                                     x.s.Sender.Mobile.Contains(term) || x.s.Receiver.Mobile.Contains(term) ||
                                     (x.s.Sender.Company != null && x.s.Sender.Company.Contains(term)) || (x.s.Receiver.Company != null && x.s.Receiver.Company.Contains(term)));
        }
        var rows = await query.OrderBy(x => x.s.BookedUtc).Take(200).Select(x => new
        {
            x.s.Id, x.s.TrackingNumber, x.s.BookedUtc, x.s.Status, x.s.PaymentMode, x.s.Sender, x.s.Receiver, x.s.OriginCity, x.s.DestinationCity,
            x.s.OriginCityId, x.s.DestinationCityId, x.c.Total, Branch = db.Branches.Where(b => b.Id == x.s.BranchId).Select(b => b.Code).FirstOrDefault(),
            Account = db.Customers.Where(a => a.Id == x.s.CustomerId).Select(a => new CustomerSummaryDto(a.Id, a.Code, a.Name, a.Status.ToString())).FirstOrDefault(),
        }).ToListAsync(ct);
        var cityIds = rows.SelectMany(r => new[] { r.OriginCityId, r.DestinationCityId }).Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToList();
        var states = await db.Cities.AsNoTracking().Where(c => cityIds.Contains(c.Id)).Select(c => new { c.Id, State = c.State.Name }).ToDictionaryAsync(c => c.Id, c => c.State, ct);
        string? State(Guid? cityId) => cityId is Guid g ? states.GetValueOrDefault(g) : null;
        return rows.Select(r =>
        {
            var receiver = r.PaymentMode == PaymentMode.ToPay;
            var who = receiver ? r.Receiver : r.Sender;
            return new UninvoicedShipmentDto(r.Id, r.TrackingNumber, r.BookedUtc, ShipmentLifecycle.Describe(r.Status), r.PaymentMode.ToString(),
                receiver ? nameof(BillToParty.Receiver) : nameof(BillToParty.Sender), who.Name, who.Mobile, who.Company,
                State(receiver ? r.DestinationCityId : r.OriginCityId), r.OriginCity, r.DestinationCity, r.Total, r.Branch ?? "", receiver ? null : r.Account);
        }).ToList();
    }

    /// <summary>The charges panel on the shipment page. Null when the caller has no billing access to the shipment.</summary>
    public async Task<ShipmentChargeDto?> ChargesAsync(Guid shipmentId, OperatorScope scope, CancellationToken ct)
    {
        var s = await db.Shipments.AsNoTracking().Where(x => x.Id == shipmentId)
            .Select(x => new { x.Id, x.TrackingNumber, x.BranchId, x.Status }).SingleOrDefaultAsync(ct);
        if (s is null || !scope.CanBillBranch(s.BranchId)) return null;
        var c = await db.ShipmentCharges.AsNoTracking().SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
        var taxName = await db.BillingSettings.AsNoTracking().Select(x => x.TaxName).SingleOrDefaultAsync(ct) ?? "Tax";
        var invoiceNumber = c?.InvoiceId is Guid inv ? await db.Invoices.AsNoTracking().Where(i => i.Id == inv).Select(i => i.Number).SingleOrDefaultAsync(ct) : null;
        var active = s.Status != ShipmentStatus.Cancelled;
        if (c is null)
            return new ShipmentChargeDto(s.Id, s.TrackingNumber, false, null, null, null, 0m, null, null, null, null, null, null, null,
                CanAdjust: false, CanReprice: active && scope.CanApproveBilling(), null,
                "Not priced: no active rate card covered this shipment's service and zone when it was booked.");
        return new ShipmentChargeDto(s.Id, s.TrackingNumber, true, c.Zone.ToString(), PricingZones.Describe(c.Zone), c.ServiceType.ToString(), c.ChargeableWeightKg,
            BillingText.Lines(c, taxName), c.AdditionalChargesNote, c.DiscountReason, c.CalculatedUtc, c.AdjustedUtc, c.InvoiceId, invoiceNumber,
            CanAdjust: active && !c.Locked && scope.CanApproveBilling(), CanReprice: active && !c.Locked && scope.CanApproveBilling(),
            BillingText.Version(c.RowVersion), c.Locked ? $"On invoice {invoiceNumber}. Void the invoice to change these charges." : null,
            new FreightQuote(c.Freight, c.RateCardId, c.CustomerRateId, c.FreightDiscountPercent).Basis);
    }

    /// <summary>Billing figures for the dashboard. Invoiced and collected use the period; the rest are as of now.</summary>
    public async Task<BillingKpisDto> KpisAsync(DashboardRange range, Guid? branchId, CancellationToken ct)
    {
        var (from, to) = (range.From, range.To);
        var today = clock.Today;
        var invoices = db.Invoices.AsNoTracking().Where(i => i.Status != InvoiceStatus.Void && (branchId == null || i.BranchId == branchId));
        var invoiced = await invoices.Where(i => i.IssueDate >= from && i.IssueDate <= to).SumAsync(i => i.Total, ct);
        var money = await db.InvoicePayments.AsNoTracking().Where(p => p.ReceivedOn >= from && p.ReceivedOn <= to && p.Kind != PaymentKind.Adjustment)
            .Where(p => branchId == null || db.Invoices.Any(i => i.Id == p.InvoiceId && i.BranchId == branchId))
            .GroupBy(p => p.Kind).Select(g => new { g.Key, Sum = g.Sum(p => p.Amount) }).ToListAsync(ct);
        var collected = money.Where(m => m.Key == PaymentKind.Payment).Sum(m => m.Sum) - money.Where(m => m.Key == PaymentKind.Refund).Sum(m => m.Sum);
        var open = invoices.Where(i => i.Status == InvoiceStatus.Issued || i.Status == InvoiceStatus.PartiallyPaid);
        var outstanding = await open.SumAsync(i => i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded, ct);
        var overdue = await open.Where(i => i.DueDate < today).GroupBy(_ => 1)
            .Select(g => new { Count = g.Count(), Sum = g.Sum(i => i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded) }).SingleOrDefaultAsync(ct);
        var codHeld = await db.CodCollections.AsNoTracking().Where(c => c.Status != CodStatus.Remitted && (branchId == null || c.BranchId == branchId)).SumAsync(c => c.Amount, ct);
        var unbilled = await (from c in db.ShipmentCharges.AsNoTracking()
                              join s in db.Shipments.AsNoTracking() on c.ShipmentId equals s.Id
                              where c.InvoiceId == null && s.Status != ShipmentStatus.Cancelled && (branchId == null || s.BranchId == branchId)
                              select c.Total).SumAsync(ct);
        return new BillingKpisDto(invoiced, collected, outstanding, overdue?.Sum ?? 0m, overdue?.Count ?? 0, codHeld, unbilled);
    }

    private IQueryable<Invoice> Filter(OperatorScope scope, string? status, string? q, DateOnly? from, DateOnly? to, Guid? branchId)
    {
        if (!scope.CanBill()) return db.Invoices.Where(_ => false);
        var branch = scope.IsAdmin ? branchId : scope.BranchId;
        var query = db.Invoices.AsNoTracking().Where(i => branch == null || i.BranchId == branch);
        var today = clock.Today;
        query = status?.Trim().ToLowerInvariant() switch
        {
            null or "" or "all" => query,
            "open" => query.Where(i => i.Status == InvoiceStatus.Issued || i.Status == InvoiceStatus.PartiallyPaid),
            "overdue" => query.Where(i => (i.Status == InvoiceStatus.Issued || i.Status == InvoiceStatus.PartiallyPaid) && i.DueDate < today),
            var s when Enum.TryParse<InvoiceStatus>(s, true, out var st) && Enum.IsDefined(st) => query.Where(i => i.Status == st),
            _ => throw new DomainValidationException("Unknown invoice status filter."),
        };
        if (from is not null) query = query.Where(i => i.IssueDate >= from);
        if (to is not null) query = query.Where(i => i.IssueDate <= to);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(i => i.Number.Contains(term) || i.BillTo.Name.Contains(term) || (i.BillTo.Company != null && i.BillTo.Company.Contains(term)) ||
                                     (i.BillTo.Mobile != null && i.BillTo.Mobile.Contains(term)) || i.Items.Any(x => x.TrackingNumber == term));
        }
        return query;
    }

    private IQueryable<InvoiceListItemDto> Project(IQueryable<Invoice> query, DateOnly today) =>
        query.Select(i => new InvoiceListItemDto(i.Id, i.Number, i.IssueDate, i.DueDate, i.BillTo.Name, i.BillTo.Company,
            db.Branches.Where(b => b.Id == i.BranchId).Select(b => b.Code).FirstOrDefault() ?? "", i.Items.Count, i.Total,
            i.Status == InvoiceStatus.Void ? 0m : i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded, i.Status.ToString(),
            (i.Status == InvoiceStatus.Issued || i.Status == InvoiceStatus.PartiallyPaid) && i.DueDate < today));
}
