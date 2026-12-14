using System.Linq.Expressions;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Shipments;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>Validated, parsed form of <see cref="ShipmentListQuery"/>.</summary>
public sealed record ShipmentFilter(string? Search, ShipmentStatus? Status, Guid? BranchId, ServiceType? ServiceType,
    DateOnly? From, DateOnly? To, bool DelayedOnly, string Sort, bool Descending, Guid? CustomerId = null)
{
    public static bool TryParse(ShipmentListQuery q, out ShipmentFilter filter, out Dictionary<string, string[]> errors)
    {
        errors = [];
        ShipmentStatus? status = null; ServiceType? service = null; DateOnly? from = null, to = null;
        if (!string.IsNullOrWhiteSpace(q.Status))
        {
            if (Enum.TryParse<ShipmentStatus>(q.Status, true, out var s) && Enum.IsDefined(s) && !char.IsDigit(q.Status[0])) status = s;
            else errors["status"] = ["Unknown status."];
        }
        if (!string.IsNullOrWhiteSpace(q.ServiceType))
        {
            if (Enum.TryParse<ServiceType>(q.ServiceType, true, out var s) && Enum.IsDefined(s) && !char.IsDigit(q.ServiceType[0])) service = s;
            else errors["serviceType"] = ["Unknown service type."];
        }
        if (!string.IsNullOrWhiteSpace(q.From)) { if (DateOnly.TryParseExact(q.From, "yyyy-MM-dd", out var d)) from = d; else errors["from"] = ["Use the format yyyy-MM-dd."]; }
        if (!string.IsNullOrWhiteSpace(q.To)) { if (DateOnly.TryParseExact(q.To, "yyyy-MM-dd", out var d)) to = d; else errors["to"] = ["Use the format yyyy-MM-dd."]; }
        if (from > to) errors["from"] = ["The start date must be on or before the end date."];
        var sort = string.IsNullOrWhiteSpace(q.Sort) ? ShipmentSortFields.BookedUtc : q.Sort.Trim().ToLowerInvariant();
        if (!AllowedSorts.Contains(sort)) errors["sort"] = [$"Sort by one of: {string.Join(", ", AllowedSorts)}."];
        var search = string.IsNullOrWhiteSpace(q.Search) ? null : q.Search.Trim();
        if (search?.Length > 100) errors["search"] = ["Search text is limited to 100 characters."];

        filter = new ShipmentFilter(search, status, q.BranchId, service, from, to, q.Delayed == true, sort, q.Descending ?? sort == ShipmentSortFields.BookedUtc, q.CustomerId);
        return errors.Count == 0;
    }

    private static readonly string[] AllowedSorts =
    [
        ShipmentSortFields.BookedUtc, ShipmentSortFields.TrackingNumber, ShipmentSortFields.Sender, ShipmentSortFields.Receiver,
        ShipmentSortFields.Origin, ShipmentSortFields.Destination, ShipmentSortFields.ServiceType, ShipmentSortFields.Status, ShipmentSortFields.ExpectedDelivery,
    ];
}

public sealed class ShipmentQueries(AppDbContext db, OperationsClock clock, ShipmentPolicy policy, DeliveryQueries delivery)
{
    public const int MaxExportRows = 10_000;

    public async Task<PagedShipmentsDto> ListAsync(OperatorScope scope, ShipmentFilter filter, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize == 0 ? 20 : pageSize, 1, 100);
        var q = Sorted(Filtered(scope, filter), filter);
        var total = await q.CountAsync(ct);
        var items = await Project(q.Skip((page - 1) * pageSize).Take(pageSize)).ToListAsync(ct);
        return new PagedShipmentsDto(total, page, pageSize, items);
    }

    public Task<List<ShipmentListItemDto>> LatestAsync(IQueryable<Shipment> source, int take, CancellationToken ct) =>
        Project(source.OrderByDescending(x => x.BookedUtc).Take(take)).ToListAsync(ct);

    public Task<List<ShipmentListItemDto>> MostOverdueAsync(IQueryable<Shipment> source, int take, CancellationToken ct)
    {
        var today = clock.Today;
        return Project(source.Where(Delayed(today)).OrderBy(x => x.ExpectedDeliveryDate).ThenBy(x => x.BookedUtc).Take(take)).ToListAsync(ct);
    }

    /// <summary>CSV export of the filtered rows (or of <paramref name="ids"/> within them). Returns null when there are too many rows.</summary>
    public async Task<(byte[] Content, int Rows)?> ExportCsvAsync(OperatorScope scope, ShipmentFilter filter, IReadOnlyCollection<Guid>? ids, CancellationToken ct)
    {
        var q = Filtered(scope, filter);
        if (ids is { Count: > 0 }) q = q.Where(x => ids.Contains(x.Id));
        if (await q.CountAsync(ct) > MaxExportRows) return null;
        var today = clock.Today;
        var rows = await Sorted(q, filter).Select(x => new
        {
            x.TrackingNumber, x.BookedUtc, x.Status, x.ServiceType, x.ShipmentType, x.TransportMode, x.ReferenceNumber,
            Branch = db.Branches.Where(b => b.Id == x.BranchId).Select(b => b.Code).FirstOrDefault(),
            x.OriginCity, x.DestinationCity, x.Sender, x.Receiver, x.Package, x.PaymentMode, x.CodAmount, x.ExpectedDeliveryDate, x.DeliveredUtc,
            Pickup = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupStaff!.DisplayName).FirstOrDefault(),
            Agent = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.DeliveryAgent!.DisplayName).FirstOrDefault(),
        }).AsNoTracking().ToListAsync(ct);

        var csv = new CsvBuilder().Row(
            "Tracking number", $"Booked ({clock.ZoneLabel})", "Status", "Service", "Shipment type", "Transport", "Reference", "Branch",
            "Origin", "Destination", "Sender", "Sender company", "Sender mobile", "Receiver", "Receiver company", "Receiver mobile", "Receiver postal code",
            "Packages", "Actual weight (kg)", "Chargeable weight (kg)", "Declared value", "Payment mode", "COD amount",
            "Expected delivery", $"Delivered ({clock.ZoneLabel})", "Delayed", "Pickup staff", "Delivery agent");
        foreach (var r in rows)
        {
            csv.Text(r.TrackingNumber).DateTime(ToLocal(r.BookedUtc)).Text(r.Status.ToString()).Text(r.ServiceType.ToString())
               .Text(r.ShipmentType.ToString()).Text(r.TransportMode.ToString()).Text(r.ReferenceNumber).Text(r.Branch)
               .Text(r.OriginCity).Text(r.DestinationCity).Text(r.Sender.Name).Text(r.Sender.Company).Text(r.Sender.Mobile)
               .Text(r.Receiver.Name).Text(r.Receiver.Company).Text(r.Receiver.Mobile).Text(r.Receiver.PostalCode)
               .Number(r.Package.Count).Number(r.Package.ActualWeightKg).Number(r.Package.ChargeableWeightKg).Number(r.Package.DeclaredValue)
               .Text(r.PaymentMode.ToString()).Number(r.CodAmount).Date(r.ExpectedDeliveryDate)
               .DateTime(r.DeliveredUtc is { } d ? ToLocal(d) : null).Bool(ShipmentPolicy.IsDelayed(r.Status, r.ExpectedDeliveryDate, today))
               .Text(r.Pickup).Text(r.Agent).EndRow();
        }
        return (csv.ToUtf8WithBom(), rows.Count);
    }

    public async Task<ShipmentDetailsDto?> DetailsAsync(Guid id, CancellationToken ct)
    {
        var s = await db.Shipments.AsNoTracking().Include(x => x.Events).Include(x => x.DeliveryAttempts).Include(x => x.PickupAttempts)
            .AsSplitQuery().SingleOrDefaultAsync(x => x.Id == id, ct);
        if (s is null) return null;
        var branchName = await db.Branches.Where(b => b.Id == s.BranchId).Select(b => b.Name).SingleOrDefaultAsync(ct);
        var a = await db.ShipmentAssignments.AsNoTracking().Where(x => x.ShipmentId == id)
            .Select(x => new ShipmentAssignmentDto(x.PickupStaffId, x.PickupStaff == null ? null : x.PickupStaff.DisplayName, x.DeliveryAgentId,
                x.DeliveryAgent == null ? null : x.DeliveryAgent.DisplayName, x.PickupScheduledUtc, x.PickedUpUtc, x.DispatchedUtc, x.OutForDeliveryUtc))
            .SingleOrDefaultAsync(ct);
        var pod = await db.ProofsOfDelivery.AsNoTracking().Where(x => x.ShipmentId == id)
            .Select(x => new ProofOfDeliveryDto(x.RecipientName, x.DeliveryNotes, x.ProofStorageKey, x.ReceivedUtc, x.Relationship, x.OtpVerified, x.CodCollected,
                x.RecordedBy.DisplayName)).SingleOrDefaultAsync(ct);
        return new ShipmentDetailsDto(
            s.Id, s.TrackingNumber, s.Sender.Name, s.Receiver.Name, s.OriginCity, s.DestinationCity, s.Status.ToString(),
            Utc(s.BookedUtc), s.DeliveredUtc is { } d ? Utc(d) : null, s.BranchId,
            s.Events.OrderBy(x => x.OccurredUtc).Select(x => new PublicEventDto(x.Status.ToString(), x.Location, x.Description, Utc(x.OccurredUtc))).ToList(),
            a, pod, branchName, s.ShipmentType.ToString(), s.ServiceType.ToString(), s.TransportMode.ToString(), s.ReferenceNumber, s.ExpectedDeliveryDate,
            s.OriginCityId, s.DestinationCityId, ShipmentFormMapper.ToDto(s.Sender), ShipmentFormMapper.ToDto(s.Receiver), ShipmentFormMapper.ToDto(s.Package),
            s.PaymentMode.ToString(), s.CodAmount, s.UpdatedUtc is { } u ? Utc(u) : null, s.CancelledUtc is { } c ? Utc(c) : null, s.CancellationReason,
            Convert.ToBase64String(s.RowVersion), ShipmentPolicy.IsDelayed(s.Status, s.ExpectedDeliveryDate, clock.Today),
            policy.CanEdit(s.Status), policy.CanEditRoute(s.Status), policy.CanCancel(s.Status),
            await delivery.ShipmentOperationsAsync(s, ct),
            s.CustomerId is Guid customerId
                ? await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => new CustomerSummaryDto(c.Id, c.Code, c.Name, c.Status.ToString())).SingleOrDefaultAsync(ct)
                : null);
    }

    internal static Expression<Func<Shipment, bool>> Delayed(DateOnly today) => x =>
        x.ExpectedDeliveryDate < today &&
        x.Status != ShipmentStatus.Delivered && x.Status != ShipmentStatus.Cancelled && x.Status != ShipmentStatus.Returned;

    internal static Expression<Func<Shipment, bool>> Active() => x =>
        x.Status != ShipmentStatus.Delivered && x.Status != ShipmentStatus.Cancelled && x.Status != ShipmentStatus.Returned;

    private IQueryable<Shipment> Filtered(OperatorScope scope, ShipmentFilter f)
    {
        var q = scope.Visible(db.Shipments.AsNoTracking(), db);
        if (f.Status is { } status) q = q.Where(x => x.Status == status);
        if (f.ServiceType is { } service) q = q.Where(x => x.ServiceType == service);
        if (f.BranchId is { } branchId) q = q.Where(x => x.BranchId == branchId);
        if (f.CustomerId is { } customerId) q = q.Where(x => x.CustomerId == customerId);
        if (f.From is { } from) { var start = clock.StartOfDayUtc(from); q = q.Where(x => x.BookedUtc >= start); }
        if (f.To is { } to) { var end = clock.StartOfDayUtc(to.AddDays(1)); q = q.Where(x => x.BookedUtc < end); }
        if (f.DelayedOnly) q = q.Where(Delayed(clock.Today));
        if (f.Search is { } term)
        {
            if (CodeLike(term) is { } code)
            {
                // Something shaped like a tracking or reference number ("CRX2026000123", "crx 2026", "PO-48213"): a prefix
                // match on the two indexed number columns is an index seek, where a contains search reads every shipment.
                q = q.Where(x => x.TrackingNumber.StartsWith(code) || (x.ReferenceNumber != null && x.ReferenceNumber.StartsWith(term)));
            }
            else
            {
                var number = TrackingNumber.TryNormalize(term, out var normalized) ? normalized : null;
                q = q.Where(x => x.TrackingNumber == number || x.TrackingNumber.Contains(term) || x.Sender.Name.Contains(term) || x.Receiver.Name.Contains(term) ||
                                 x.Sender.Mobile.Contains(term) || x.Receiver.Mobile.Contains(term) || x.OriginCity.Contains(term) ||
                                 x.DestinationCity.Contains(term) || (x.ReferenceNumber != null && x.ReferenceNumber.Contains(term)));
            }
        }
        return q;
    }

    /// <summary>
    /// Letters followed by at least four digits, ignoring spaces and hyphens ("CRX2026000123", "crx-2026", "PO 48213"),
    /// returned upper-cased without separators; otherwise null. Names, cities, phone numbers and short codes are not code-like.
    /// </summary>
    public static string? CodeLike(string term)
    {
        var compact = new string(term.Where(c => c != ' ' && c != '-').ToArray()).ToUpperInvariant();
        var letters = compact.TakeWhile(char.IsAsciiLetter).Count();
        var digits = compact.Length - letters;
        return letters is >= 2 and <= 6 && digits >= 4 && compact.Skip(letters).All(char.IsAsciiDigit) ? compact : null;
    }

    private static IQueryable<Shipment> Sorted(IQueryable<Shipment> q, ShipmentFilter f)
    {
        // The default (booking time) order breaks ties by id in the same direction, so the BookedUtc index can be read in
        // order and only the requested page is touched. Ascending ids under descending times forced a sort of every row.
        // Not with a free-text search: walking the index newest-first while testing "contains" on each row is fast when
        // matches are common, but a term that matches nothing then costs one lookup per shipment (seconds at 200,000).
        if (f.Sort == ShipmentSortFields.BookedUtc && (f.Search is null || CodeLike(f.Search) is not null))
            return f.Descending ? q.OrderByDescending(x => x.BookedUtc).ThenByDescending(x => x.Id) : q.OrderBy(x => x.BookedUtc).ThenBy(x => x.Id);

        IOrderedQueryable<Shipment> ordered = f.Sort switch
        {
            ShipmentSortFields.TrackingNumber => Order(q, x => x.TrackingNumber, f.Descending),
            ShipmentSortFields.Sender => Order(q, x => x.Sender.Name, f.Descending),
            ShipmentSortFields.Receiver => Order(q, x => x.Receiver.Name, f.Descending),
            ShipmentSortFields.Origin => Order(q, x => x.OriginCity, f.Descending),
            ShipmentSortFields.Destination => Order(q, x => x.DestinationCity, f.Descending),
            ShipmentSortFields.ServiceType => Order(q, x => x.ServiceType, f.Descending),
            ShipmentSortFields.Status => Order(q, x => x.Status, f.Descending),
            ShipmentSortFields.ExpectedDelivery => Order(q, x => x.ExpectedDeliveryDate, f.Descending),
            _ => Order(q, x => x.BookedUtc, f.Descending),
        };
        // Stable paging: break ties by booking time, then id.
        return ordered.ThenByDescending(x => x.BookedUtc).ThenBy(x => x.Id);
    }

    private static IOrderedQueryable<Shipment> Order<TKey>(IQueryable<Shipment> q, Expression<Func<Shipment, TKey>> key, bool descending) =>
        descending ? q.OrderByDescending(key) : q.OrderBy(key);

    private IQueryable<ShipmentListItemDto> Project(IQueryable<Shipment> q)
    {
        var today = clock.Today;
        return q.Select(x => new ShipmentListItemDto(
            x.Id, x.TrackingNumber, x.Sender.Name, x.Receiver.Name, x.OriginCity, x.DestinationCity, x.Status.ToString(), x.BookedUtc,
            x.ServiceType.ToString(), x.ExpectedDeliveryDate,
            db.Branches.Where(b => b.Id == x.BranchId).Select(b => b.Code).FirstOrDefault(),
            db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupStaff!.DisplayName).FirstOrDefault(),
            db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.DeliveryAgent!.DisplayName).FirstOrDefault(),
            x.ExpectedDeliveryDate < today && x.Status != ShipmentStatus.Delivered && x.Status != ShipmentStatus.Cancelled && x.Status != ShipmentStatus.Returned));
    }

    private DateTime ToLocal(DateTime utc) => TimeZoneInfo.ConvertTimeFromUtc(Utc(utc), clock.Zone);
    private static DateTime Utc(DateTime value) => DateTime.SpecifyKind(value, DateTimeKind.Utc);
}
