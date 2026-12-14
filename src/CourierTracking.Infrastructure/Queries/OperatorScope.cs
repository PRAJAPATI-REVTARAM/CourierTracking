using System.Security.Claims;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>
/// Who the caller is in operational terms, and which shipments that lets them see or act on. One place for the
/// branch-level and assignment-level isolation rules used by lists, details, exports and operations.
/// </summary>
public sealed record OperatorScope(string UserId, bool IsAdmin, bool IsBranchManager, bool IsStaff, bool IsDeliveryAgent, Guid? BranchId, bool BranchActive)
{
    public static async Task<OperatorScope> ResolveAsync(ClaimsPrincipal principal, AppDbContext db, CancellationToken ct)
    {
        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub") ?? "";
        var user = await db.Users.AsNoTracking().Where(u => u.Id == userId)
            .Select(u => new { u.BranchId, Active = u.Branch != null && u.Branch.IsActive })
            .SingleOrDefaultAsync(ct);
        return new OperatorScope(userId,
            principal.IsInRole(StaffRoles.Admin), principal.IsInRole(StaffRoles.BranchManager),
            principal.IsInRole(StaffRoles.Staff), principal.IsInRole(StaffRoles.DeliveryAgent),
            user?.BranchId, user?.Active ?? false);
    }

    /// <summary>Branch whose figures a branch manager may see; null for administrators (all branches).</summary>
    public Guid? ManagedBranchId => IsAdmin ? null : IsBranchManager && BranchActive ? BranchId : null;

    public bool CanViewDashboard => IsAdmin || (IsBranchManager && BranchActive && BranchId.HasValue);

    /// <summary>
    /// Shipments the caller may see. Admin: all. Others need an active branch.
    /// Branch manager: shipments booked at, or currently held by, their branch; shipments on a manifest heading to their
    /// branch; and unassigned Booked shipments (so they can claim them).
    /// Staff: their branch's shipments where they are the pickup staff.
    /// Delivery agent: shipments held by their branch and assigned to them for delivery.
    /// </summary>
    public IQueryable<Shipment> Visible(IQueryable<Shipment> shipments, AppDbContext db)
    {
        if (IsAdmin) return shipments;
        if (BranchId is not Guid branchId || !BranchActive) return shipments.Where(_ => false);
        var userId = UserId;
        if (IsBranchManager)
            return shipments.Where(x => x.BranchId == branchId || x.HandlingBranchId == branchId ||
                                        (x.BranchId == null && x.Status == ShipmentStatus.Booked) ||
                                        db.DispatchManifestItems.Any(i => i.ShipmentId == x.Id && i.Status == ManifestItemStatus.Loaded &&
                                                                          db.DispatchManifests.Any(m => m.Id == i.ManifestId && m.DestinationBranchId == branchId)));
        if (IsStaff)
            return shipments.Where(x => x.BranchId == branchId && db.ShipmentAssignments.Any(a => a.ShipmentId == x.Id && a.PickupStaffId == userId));
        if (IsDeliveryAgent)
            return shipments.Where(x => x.HandlingBranchId == branchId && db.ShipmentAssignments.Any(a => a.ShipmentId == x.Id && a.DeliveryAgentId == userId));
        return shipments.Where(_ => false);
    }

    /// <summary>
    /// Whether the caller may perform operations (assign, pick up, dispatch, deliver, edit, cancel) on a shipment.
    /// Operations follow custody: only the branch currently holding the shipment acts on it. Unassigned shipments are not
    /// operable by branch managers until claimed. Staff and agents additionally need to be assigned to the shipment.
    /// </summary>
    public async Task<bool> CanOperateAsync(Guid shipmentId, AppDbContext db, CancellationToken ct)
    {
        if (IsAdmin) return true;
        var shipment = await db.Shipments.AsNoTracking().Where(x => x.Id == shipmentId).Select(x => new { x.HandlingBranchId }).SingleOrDefaultAsync(ct);
        if (shipment is null) return false;
        var assignment = IsBranchManager ? null : await db.ShipmentAssignments.AsNoTracking().Where(a => a.ShipmentId == shipmentId)
            .Select(a => new { a.PickupStaffId, a.DeliveryAgentId }).SingleOrDefaultAsync(ct);
        return CanOperate(shipment.HandlingBranchId, assignment?.PickupStaffId, assignment?.DeliveryAgentId);
    }

    /// <summary>The rule behind <see cref="CanOperateAsync"/>, for shipments already loaded (bulk operations).</summary>
    public bool CanOperate(Guid? handlingBranchId, string? pickupStaffId, string? deliveryAgentId)
    {
        if (IsAdmin) return true;
        if (BranchId is not Guid branchId || !BranchActive || handlingBranchId != branchId) return false;
        if (IsBranchManager) return true;
        if (IsStaff) return pickupStaffId == UserId;
        if (IsDeliveryAgent) return deliveryAgentId == UserId;
        return false;
    }

    /// <summary>Hub operations (manifests, holds, returns) at a branch: administrators anywhere, branch managers at their own active branch.</summary>
    public bool CanRunBranch(Guid branchId) => IsAdmin || (IsBranchManager && BranchActive && BranchId == branchId);
}
