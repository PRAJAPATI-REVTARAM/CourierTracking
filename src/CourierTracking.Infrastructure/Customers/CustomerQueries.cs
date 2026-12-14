using System.Globalization;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Billing;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Customers;

/// <summary>Read models for customer accounts: the list, the account page, its activity history and the booking form's picker.</summary>
public sealed class CustomerQueries(AppDbContext db, OperationsClock clock)
{
    public const int MaxPageSize = 100;

    /// <summary>What a customer owes and has booked but not yet been invoiced for, across all branches.</summary>
    public sealed record CreditFigures(decimal Outstanding, decimal Overdue, int OpenInvoices, decimal Uninvoiced);

    public async Task<PagedResult<CustomerListItemDto>> ListAsync(OperatorScope scope, string? q, string? type, string? status, Guid? branchId,
        int page, int pageSize, CancellationToken ct)
    {
        if (!scope.CanUseCustomers()) throw new ForbiddenOperationException("You do not have access to customer accounts.");
        (page, pageSize) = (Math.Max(1, page), Math.Clamp(pageSize, 1, MaxPageSize));
        var query = scope.Visible(db.Customers.AsNoTracking());
        if (!string.IsNullOrWhiteSpace(type)) { var t = Parse<CustomerType>(type, "Unknown customer type."); query = query.Where(c => c.Type == t); }
        if (string.IsNullOrWhiteSpace(status)) query = query.Where(c => c.Status != CustomerStatus.Closed);
        else if (!status.Trim().Equals("all", StringComparison.OrdinalIgnoreCase))
        {
            var st = Parse<CustomerStatus>(status, "Unknown customer status.");
            query = query.Where(c => c.Status == st);
        }
        if (scope.IsAdmin && branchId is { } b) query = b == Guid.Empty ? query.Where(c => c.HomeBranchId == null) : query.Where(c => c.HomeBranchId == b);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            if (term.Length > 100) throw new DomainValidationException("Search text is limited to 100 characters.");
            var digits = new string(term.Where(char.IsAsciiDigit).ToArray());
            query = query.Where(c => c.Name.Contains(term) || c.Code.Contains(term) || (c.ContactPerson != null && c.ContactPerson.Contains(term)) ||
                                     (digits.Length >= 4 && c.Mobile.Contains(digits)) || (c.TaxId != null && c.TaxId.Contains(term)) ||
                                     (c.Email != null && c.Email.Contains(term)));
        }
        var total = await query.CountAsync(ct);
        // Booking counts follow the caller's shipment scope, as on the account page; the balance owed is the whole account's.
        var visible = scope.Visible(db.Shipments.AsNoTracking(), db);
        var rows = await query.OrderBy(c => c.Name).ThenBy(c => c.Code).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new
            {
                c.Id, c.Code, c.Type, c.Name, c.ContactPerson, c.Mobile, c.Email, c.Status, c.CreditLimit,
                City = c.Addresses.OrderByDescending(a => a.IsDefault).ThenBy(a => a.CreatedUtc).Select(a => a.City).FirstOrDefault(),
                Branch = db.Branches.Where(x => x.Id == c.HomeBranchId).Select(x => x.Name).FirstOrDefault(),
                Outstanding = db.Invoices.Where(i => i.CustomerId == c.Id && i.Status != InvoiceStatus.Void)
                    .Sum(i => (decimal?)(i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded)) ?? 0m,
                Shipments = visible.Count(s => s.CustomerId == c.Id),
                Last = visible.Where(s => s.CustomerId == c.Id).Max(s => (DateTime?)s.BookedUtc),
            }).ToListAsync(ct);
        return new PagedResult<CustomerListItemDto>(total, page, pageSize, rows.Select(r => new CustomerListItemDto(r.Id, r.Code, r.Type.ToString(), r.Name,
            r.ContactPerson, r.Mobile, r.Email, r.City, r.Branch, r.Status.ToString(), r.CreditLimit, r.Outstanding, r.Shipments,
            r.Last is { } l ? Utc(l) : null)).ToList());
    }

    public async Task<CustomerDetailsDto> DetailsAsync(Guid id, OperatorScope scope, CancellationToken ct)
    {
        var c = await db.Customers.AsNoTracking().Include(x => x.Addresses).Include(x => x.Rates).AsSplitQuery().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (c is null || !scope.CanSee(c.HomeBranchId)) throw new KeyNotFoundException("Customer not found.");
        var branchName = c.HomeBranchId is { } b ? await db.Branches.AsNoTracking().Where(x => x.Id == b).Select(x => x.Name).SingleOrDefaultAsync(ct) : null;
        var companyTerms = await db.BillingSettings.AsNoTracking().Select(s => (int?)s.PaymentTermsDays).SingleOrDefaultAsync(ct) ?? 0;
        var credit = await CreditAsync(db, c.Id, clock.Today, null, ct);
        var position = new CustomerCredit.Position(c.CreditLimit, credit.Outstanding, credit.Uninvoiced);

        var mine = scope.Visible(db.Shipments.AsNoTracking(), db).Where(s => s.CustomerId == c.Id);
        var stats = await mine.GroupBy(_ => 1).Select(g => new
        {
            Total = g.Count(),
            Delivered = g.Count(s => s.Status == ShipmentStatus.Delivered),
            Returned = g.Count(s => s.Status == ShipmentStatus.Returned),
            Cancelled = g.Count(s => s.Status == ShipmentStatus.Cancelled),
            First = g.Min(s => s.BookedUtc),
            Last = g.Max(s => s.BookedUtc),
        }).SingleOrDefaultAsync(ct);

        var standard = await db.RateCards.AsNoTracking().Where(r => r.IsActive)
            .Select(r => new { r.ServiceType, r.Zone, r.BasePrice }).ToListAsync(ct);
        var rates = c.Rates.OrderBy(r => r.ServiceType).ThenBy(r => r.Zone).Select(r => new CustomerRateDto(r.Id, r.ServiceType.ToString(), r.Zone.ToString(),
            PricingZones.Describe(r.Zone), r.BaseWeightKg, r.BasePrice, r.AdditionalWeightStepKg, r.AdditionalStepPrice, r.MinimumCharge, r.IsActive,
            standard.FirstOrDefault(s => s.ServiceType == r.ServiceType && s.Zone == r.Zone)?.BasePrice)).ToList();

        var editProfile = scope.CanEditProfile(c.HomeBranchId);
        var can = new CustomerPermissionsDto(
            EditProfile: editProfile,
            EditTerms: scope.IsAdmin,
            EditPricing: scope.IsAdmin,
            ChangeStatus: c.Status == CustomerStatus.Closed ? scope.IsAdmin : scope.CanHold(c.HomeBranchId),
            CloseAccount: scope.IsAdmin && c.Status != CustomerStatus.Closed,
            AddNotes: true,
            Book: c.Status == CustomerStatus.Active && scope.CanUseCustomers());

        return new CustomerDetailsDto(c.Id, c.Code, c.Type.ToString(), c.Name, c.ContactPerson, c.Mobile, c.Email, c.TaxId, c.Notes, c.HomeBranchId, branchName,
            c.Status.ToString(), c.StatusReason, Utc(c.CreatedUtc), Utc(c.UpdatedUtc), Convert.ToBase64String(c.RowVersion),
            new CustomerCreditDto(c.CreditLimit, c.PaymentTermsDays, companyTerms, c.FreightDiscountPercent, credit.Outstanding, credit.Overdue,
                credit.OpenInvoices, credit.Uninvoiced, position.Exposure, position.Available),
            new CustomerStatsDto(stats?.Total ?? 0, (stats?.Total ?? 0) - (stats?.Delivered ?? 0) - (stats?.Returned ?? 0) - (stats?.Cancelled ?? 0),
                stats?.Delivered ?? 0, stats?.Returned ?? 0, stats?.Cancelled ?? 0, stats is null ? null : Utc(stats.First), stats is null ? null : Utc(stats.Last)),
            c.Addresses.OrderByDescending(a => a.IsDefault).ThenBy(a => a.CreatedUtc).Select(Address).ToList(), rates, can);
    }

    /// <summary>
    /// Outstanding is what open invoices still owe (overdue: past their due date). Uninvoiced is the priced value of the customer's
    /// bookings that are on no invoice yet, leaving out cancelled and to-pay bookings (the receiver pays those).
    /// </summary>
    public static async Task<CreditFigures> CreditAsync(AppDbContext db, Guid customerId, DateOnly today, Guid? excludeShipmentId, CancellationToken ct)
    {
        var open = await db.Invoices.AsNoTracking().Where(i => i.CustomerId == customerId && i.Status != InvoiceStatus.Void)
            .Select(i => new { Balance = i.Total - i.AmountAdjusted - i.AmountPaid + i.AmountRefunded, i.DueDate })
            .Where(i => i.Balance != 0).ToListAsync(ct);
        var uninvoiced = await (from c in db.ShipmentCharges.AsNoTracking()
                                join s in db.Shipments.AsNoTracking() on c.ShipmentId equals s.Id
                                where s.CustomerId == customerId && c.InvoiceId == null && s.Status != ShipmentStatus.Cancelled &&
                                      s.PaymentMode != PaymentMode.ToPay && s.Id != excludeShipmentId
                                select (decimal?)c.Total).SumAsync(ct) ?? 0m;
        return new CreditFigures(open.Sum(i => i.Balance), open.Where(i => i.Balance > 0 && i.DueDate < today).Sum(i => i.Balance),
            open.Count(i => i.Balance > 0), uninvoiced);
    }

    /// <summary>
    /// The account's history, newest first: account changes and notes, plus the bookings the caller can see and the invoices and
    /// payments of the branches the caller can bill.
    /// </summary>
    public async Task<List<CustomerActivityDto>> ActivityAsync(Guid id, OperatorScope scope, int take, CancellationToken ct)
    {
        var home = await db.Customers.AsNoTracking().Where(c => c.Id == id).Select(c => new { c.HomeBranchId }).SingleOrDefaultAsync(ct);
        if (home is null || !scope.CanSee(home.HomeBranchId)) throw new KeyNotFoundException("Customer not found.");
        take = Math.Clamp(take, 1, 200);

        var notes = await db.CustomerActivities.AsNoTracking().Where(a => a.CustomerId == id).OrderByDescending(a => a.OccurredUtc).Take(take)
            .Select(a => new { a.OccurredUtc, a.Kind, a.Summary, User = db.Users.Where(u => u.Id == a.UserId).Select(u => u.DisplayName).FirstOrDefault() })
            .ToListAsync(ct);
        var list = notes.Select(a => new CustomerActivityDto(Utc(a.OccurredUtc), a.Kind.ToString(), a.Summary, a.User, null)).ToList();

        var bookings = await scope.Visible(db.Shipments.AsNoTracking(), db).Where(s => s.CustomerId == id).OrderByDescending(s => s.BookedUtc).Take(take)
            .Select(s => new
            {
                s.Id, s.TrackingNumber, s.BookedUtc, s.DestinationCity, s.Status,
                CreatedByUserId = s.Events.Where(e => e.Status == ShipmentStatus.Booked).OrderBy(e => e.OccurredUtc).Select(e => e.RecordedByUserId).FirstOrDefault(),
            }).ToListAsync(ct);
        var bookers = bookings.Select(b => b.CreatedByUserId).Where(x => x != null).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => bookers.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        list.AddRange(bookings.Select(b => new CustomerActivityDto(Utc(b.BookedUtc), "Booking",
            $"Booked {b.TrackingNumber} to {b.DestinationCity} ({ShipmentLifecycle.Describe(b.Status).ToLowerInvariant()} now)",
            b.CreatedByUserId is { } u ? names.GetValueOrDefault(u) : null, $"/admin/shipment/{b.Id}")));

        if (scope.CanBill())
        {
            var branch = scope.BillingBranch();
            var invoices = db.Invoices.AsNoTracking().Where(i => i.CustomerId == id && (branch == null || i.BranchId == branch));
            var issued = await invoices.OrderByDescending(i => i.IssuedUtc).Take(take)
                .Select(i => new { i.Id, i.Number, i.IssuedUtc, i.Total, i.Status }).ToListAsync(ct);
            list.AddRange(issued.Select(i => new CustomerActivityDto(Utc(i.IssuedUtc), "Invoice",
                $"Invoice {i.Number} issued for {Rupees(i.Total)}{(i.Status == InvoiceStatus.Void ? " (void)" : "")}", null, $"/admin/invoices/{i.Id}")));
            var payments = await invoices.SelectMany(i => i.Payments.Select(p => new { InvoiceId = i.Id, i.Number, p.Kind, p.Amount, p.RecordedUtc, p.RecordedByUserId }))
                .OrderByDescending(p => p.RecordedUtc).Take(take).ToListAsync(ct);
            var payers = payments.Select(p => p.RecordedByUserId).Distinct().ToList();
            var payerNames = await db.Users.AsNoTracking().Where(u => payers.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
            list.AddRange(payments.Select(p => new CustomerActivityDto(Utc(p.RecordedUtc), "Payment",
                $"{PaymentText(p.Kind)} {Rupees(p.Amount)} on {p.Number}", payerNames.GetValueOrDefault(p.RecordedByUserId), $"/admin/invoices/{p.InvoiceId}")));
        }
        return list.OrderByDescending(a => a.OccurredUtc).Take(take).ToList();
    }

    /// <summary>Accounts for the booking form: open accounts the caller can see, matched on name, code, mobile or GSTIN.</summary>
    public async Task<List<CustomerLookupDto>> LookupAsync(OperatorScope scope, string? q, int take, CancellationToken ct)
    {
        if (!scope.CanUseCustomers()) return [];
        take = Math.Clamp(take, 1, 25);
        var query = scope.Visible(db.Customers.AsNoTracking()).Where(c => c.Status != CustomerStatus.Closed);
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            if (term.Length > 100) term = term[..100];
            var digits = new string(term.Where(char.IsAsciiDigit).ToArray());
            query = query.Where(c => c.Name.Contains(term) || c.Code.Contains(term) || (c.ContactPerson != null && c.ContactPerson.Contains(term)) ||
                                     (digits.Length >= 4 && c.Mobile.Contains(digits)) || (c.TaxId != null && c.TaxId == term.ToUpper()));
        }
        var rows = await query.OrderBy(c => c.Name).Take(take).Include(c => c.Addresses).AsSplitQuery().ToListAsync(ct);
        var result = new List<CustomerLookupDto>(rows.Count);
        foreach (var c in rows)
        {
            decimal? available = null;
            if (c.OnCredit)
            {
                var credit = await CreditAsync(db, c.Id, clock.Today, null, ct);
                available = new CustomerCredit.Position(c.CreditLimit, credit.Outstanding, credit.Uninvoiced).Available;
            }
            var a = c.DefaultAddress;
            var sender = a is null ? null : new ContactDto(
                c.Type == CustomerType.Business ? a.ContactName ?? c.ContactPerson ?? c.Name : a.ContactName ?? c.Name,
                c.Type == CustomerType.Business ? c.Name : null, a.Mobile ?? c.Mobile, c.Email, a.AddressLine1, a.AddressLine2, a.PostalCode);
            result.Add(new CustomerLookupDto(c.Id, c.Code, c.Name, c.Type.ToString(), c.ContactPerson, c.Mobile, c.Status.ToString(), c.StatusReason,
                c.OnCredit, available, sender, a?.CityId, a?.City));
        }
        return result;
    }

    public async Task<CustomerSummaryDto?> SummaryAsync(Guid? id, CancellationToken ct) => id is not Guid g ? null :
        await db.Customers.AsNoTracking().Where(c => c.Id == g).Select(c => new CustomerSummaryDto(c.Id, c.Code, c.Name, c.Status.ToString())).SingleOrDefaultAsync(ct);

    private static CustomerAddressDto Address(CustomerAddress a) =>
        new(a.Id, a.Label, a.ContactName, a.Mobile, a.AddressLine1, a.AddressLine2, a.CityId, a.City, a.StateName, a.PostalCode, a.IsDefault);

    private static string PaymentText(PaymentKind kind) => kind switch
    {
        PaymentKind.Refund => "Refund of",
        PaymentKind.Adjustment => "Adjustment of",
        _ => "Payment of",
    };

    private static T Parse<T>(string? value, string message) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && !char.IsDigit(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), true, out var v) && Enum.IsDefined(v)
            ? v : throw new DomainValidationException(message);

    private static string Rupees(decimal amount) => "₹" + amount.ToString("#,##0.00", CultureInfo.GetCultureInfo("en-IN"));
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
