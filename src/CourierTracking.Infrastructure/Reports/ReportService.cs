using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Reports;

/// <summary>
/// Runs the §13 reports. Every figure comes from a SQL aggregate or a paged SQL query; summaries (a row per day, status,
/// branch, person…) are small and are paged after aggregation. <see cref="ReportRequest.BranchId"/> must already be the
/// branch the caller may see (the endpoint applies the scope).
/// <para>Branch rule: figures about bookings follow the booking branch; open shipments (pending, delayed, returns) also
/// count at the branch currently holding them; invoices and COD follow the branch that issued or collected them; staff
/// follow their own branch.</para>
/// </summary>
public sealed partial class ReportService(AppDbContext db, OperationsClock clock)
{
    public async Task<ReportResultDto> RunAsync(ReportRequest r, CancellationToken ct)
    {
        var table = r.Definition.Kind switch
        {
            ReportKinds.DailyBookings => await DailyBookingsAsync(r, ct),
            ReportKinds.ShipmentStatus => await ShipmentStatusAsync(r, ct),
            ReportKinds.PendingDeliveries => await OpenShipmentsAsync(r, delayedOnly: false, ct),
            ReportKinds.DelayedShipments => await OpenShipmentsAsync(r, delayedOnly: true, ct),
            ReportKinds.Returns => await ReturnsAsync(r, ct),
            ReportKinds.DeliveryPerformance => await DeliveryPerformanceAsync(r, ct),
            ReportKinds.BranchPerformance => await BranchPerformanceAsync(r, ct),
            ReportKinds.StaffPerformance => await StaffPerformanceAsync(r, ct),
            ReportKinds.Revenue => await RevenueAsync(r, ct),
            ReportKinds.CodCollections => await CodCollectionsAsync(r, ct),
            ReportKinds.Tax => await TaxAsync(r, ct),
            ReportKinds.CustomerShipments => await CustomerShipmentsAsync(r, ct),
            ReportKinds.AuditActivity => await AuditActivityAsync(r, ct),
            ReportKinds.Outstanding => await OutstandingAsync(r, ct),
            _ => throw new InvalidOperationException($"Unknown report {r.Definition.Kind}."),
        };
        return table.ToResult(r, clock, r.Definition.Title);
    }

    private int Skip(ReportRequest r) => (r.Page - 1) * r.PageSize;

    /// <summary>Shipments booked in the period at the branch, with the service and payment filters.</summary>
    private IQueryable<Shipment> BookedIn(ReportRequest r)
    {
        var (start, end, branch) = (r.StartUtc, r.EndUtc, r.BranchId);
        var q = db.Shipments.AsNoTracking().Where(x => x.BookedUtc >= start && x.BookedUtc < end);
        if (branch is not null) q = q.Where(x => x.BranchId == branch);
        if (r.ServiceType is { } service) q = q.Where(x => x.ServiceType == service);
        if (r.PaymentMode is { } payment) q = q.Where(x => x.PaymentMode == payment);
        return q;
    }

    /// <summary>Tracking or reference number prefix when the term looks like one; otherwise names and cities containing it.</summary>
    private static IQueryable<Shipment> SearchShipments(IQueryable<Shipment> q, string? term)
    {
        if (term is null) return q;
        if (ShipmentQueries.CodeLike(term) is { } code)
            return q.Where(x => x.TrackingNumber.StartsWith(code) || (x.ReferenceNumber != null && x.ReferenceNumber.StartsWith(term)));
        return q.Where(x => x.Receiver.Name.Contains(term) || x.Sender.Name.Contains(term) || (x.Sender.Company != null && x.Sender.Company.Contains(term))
                            || x.DestinationCity.Contains(term) || x.OriginCity.Contains(term));
    }

    private async Task<Dictionary<Guid, (string Code, string Name)>> BranchNamesAsync(CancellationToken ct) =>
        await db.Branches.AsNoTracking().Select(b => new { b.Id, b.Code, b.Name }).ToDictionaryAsync(b => b.Id, b => (b.Code, b.Name), ct);

    private static string BranchLabel(Dictionary<Guid, (string Code, string Name)> names, Guid? id) =>
        id is { } g && names.TryGetValue(g, out var b) ? b.Name : "Central / unassigned";
}
