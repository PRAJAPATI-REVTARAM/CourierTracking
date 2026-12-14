using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Billing;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>
/// The notification bell: counts of work waiting for the signed-in user. Nothing is stored; every count is a live query
/// over the same scope rules as the lists it links to (branch custody for desks, assignment for staff and agents).
/// </summary>
public sealed class AlertQueries(AppDbContext db, OperationsClock clock)
{
    /// <summary>Cash collected at the door is expected at the branch within a day.</summary>
    public static readonly TimeSpan CodDepositDue = TimeSpan.FromHours(24);
    /// <summary>Failed customer messages are shown to administrators for a week.</summary>
    public static readonly TimeSpan FailedNotificationWindow = TimeSpan.FromDays(7);

    private static readonly ShipmentStatus[] ReadyStatuses = [ShipmentStatus.InTransit, ShipmentStatus.ArrivedAtDestination];

    public async Task<AlertsDto> ForAsync(OperatorScope scope, CancellationToken ct)
    {
        var now = clock.UtcNow;
        var today = clock.Today;
        var items = new List<AlertDto>();
        void Add(string key, string severity, int count, DateTime? oldest = null)
        {
            if (count > 0) items.Add(new AlertDto(key, severity, count, oldest));
        }

        var visible = scope.Visible(db.Shipments.AsNoTracking(), db);
        // Desks work on what the branch holds, as in the pickup and delivery queues.
        var custody = scope.IsAdmin ? visible : scope.BranchId is Guid own ? visible.Where(x => x.HandlingBranchId == own) : visible.Where(_ => false);
        var managerOrAdmin = scope.IsAdmin || scope.IsBranchManager;
        var deskUser = managerOrAdmin || scope.IsDeliveryAgent;

        if (deskUser)
        {
            var holds = await custody.Where(x => ShipmentLifecycle.HoldStatuses.Contains(x.Status))
                .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Oldest = g.Min(x => x.UpdatedUtc) }).SingleOrDefaultAsync(ct);
            Add(AlertKeys.Exceptions, "critical", holds?.Count ?? 0, holds?.Oldest);
        }
        if (scope.IsAdmin)
        {
            var since = now - FailedNotificationWindow;
            var failed = await db.NotificationMessages.AsNoTracking().Where(m => m.Status == NotificationStatus.Failed && m.CreatedUtc >= since)
                .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Oldest = g.Min(x => x.CreatedUtc) }).SingleOrDefaultAsync(ct);
            Add(AlertKeys.FailedNotifications, "critical", failed?.Count ?? 0, failed?.Oldest);
        }

        Add(AlertKeys.Delayed, "warning", await visible.CountAsync(ShipmentQueries.Delayed(today), ct));
        if (deskUser)
            Add(AlertKeys.FailedDeliveries, "warning", await custody.CountAsync(x => x.Status == ShipmentStatus.DeliveryFailed, ct));
        if (managerOrAdmin)
        {
            Add(AlertKeys.FailedPickups, "warning", await custody.CountAsync(x => x.Status == ShipmentStatus.PickupFailed, ct));
            var cod = db.CodCollections.AsNoTracking().Where(c => c.Status == CodStatus.Collected && c.CollectedUtc < now - CodDepositDue);
            if (!scope.IsAdmin) cod = cod.Where(c => c.BranchId == scope.BranchId);
            var codDue = await cod.GroupBy(_ => 1).Select(g => new { Count = g.Count(), Oldest = g.Min(x => x.CollectedUtc) }).SingleOrDefaultAsync(ct);
            Add(AlertKeys.CodNotDeposited, "warning", codDue?.Count ?? 0, codDue?.Oldest);
            if (scope.CanBill())
            {
                var invoices = db.Invoices.AsNoTracking().Where(i => (i.Status == InvoiceStatus.Issued || i.Status == InvoiceStatus.PartiallyPaid) && i.DueDate < today);
                if (scope.BillingBranch() is Guid billingBranch) invoices = invoices.Where(i => i.BranchId == billingBranch);
                Add(AlertKeys.OverdueInvoices, "warning", await invoices.CountAsync(ct));
            }
            var unscheduled = await custody.Where(x => x.Status == ShipmentStatus.Booked)
                .GroupBy(_ => 1).Select(g => new { Count = g.Count(), Oldest = g.Min(x => x.BookedUtc) }).SingleOrDefaultAsync(ct);
            Add(AlertKeys.UnscheduledPickups, "info", unscheduled?.Count ?? 0, unscheduled?.Oldest);
            var inbound = db.DispatchManifests.AsNoTracking().Where(m => m.Status == ManifestStatus.Dispatched);
            if (!scope.IsAdmin) inbound = scope.BranchId is Guid branch && scope.BranchActive ? inbound.Where(m => m.DestinationBranchId == branch) : inbound.Where(_ => false);
            Add(AlertKeys.InboundManifests, "info", await inbound.CountAsync(ct));
        }
        if (scope.IsStaff)
            Add(AlertKeys.MyPickups, "info", await visible.CountAsync(x => x.Status == ShipmentStatus.PickupScheduled, ct));
        if (scope.IsDeliveryAgent)
        {
            var loaded = db.DispatchManifestItems.Where(i => i.Status == ManifestItemStatus.Loaded);
            Add(AlertKeys.MyDeliveries, "info", await visible.CountAsync(x => ReadyStatuses.Contains(x.Status) && !loaded.Any(i => i.ShipmentId == x.Id), ct));
        }
        return new AlertsDto(now, items);
    }
}
