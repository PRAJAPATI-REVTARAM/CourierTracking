using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>Branch and staff read models. Roles are joined in SQL rather than loaded per user (no N+1 queries).</summary>
public sealed class OrganizationQueries(AppDbContext db, OperationsClock clock)
{
    public async Task<List<BranchDto>> BranchesAsync(Guid? onlyBranchId, CancellationToken ct)
    {
        var managers = await ManagersAsync(onlyBranchId, ct);
        var rows = await db.Branches.AsNoTracking()
            .Where(b => onlyBranchId == null || b.Id == onlyBranchId)
            .OrderBy(b => b.Code)
            .Select(b => new
            {
                b.Id, b.Code, b.Name, b.City, b.Address, b.IsActive, b.Type, b.CityId, b.PostalCode, b.ContactNumber, b.OperatingHours,
                StaffCount = b.Staff.Count,
                Active = db.Shipments.Count(s => s.HandlingBranchId == b.Id && s.Status != ShipmentStatus.Delivered && s.Status != ShipmentStatus.Cancelled && s.Status != ShipmentStatus.Returned),
            }).ToListAsync(ct);
        return rows.Select(b => new BranchDto(b.Id, b.Code, b.Name, b.City, b.Address, b.IsActive, b.StaffCount, b.Type.ToString(), b.CityId,
            b.PostalCode, b.ContactNumber, b.OperatingHours, b.Active, managers.GetValueOrDefault(b.Id) ?? [])).ToList();
    }

    public async Task<BranchDetailsDto?> BranchDetailsAsync(Guid id, CancellationToken ct)
    {
        var branch = (await BranchesAsync(id, ct)).SingleOrDefault();
        if (branch is null) return null;

        var staff = await StaffAsync(null, null, id, ct);
        // Inventory is what the branch holds now (custody), wherever the shipments were booked.
        var inventory = await db.Shipments.AsNoTracking().Where(s => s.HandlingBranchId == id).GroupBy(s => s.Status)
            .Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        var statusCounts = Enum.GetValues<ShipmentStatus>()
            .Select(s => new StatusCountDto(s.ToString(), inventory.FirstOrDefault(x => x.Key == s)?.Count ?? 0)).ToList();

        var today = clock.Today;
        var start = clock.StartOfDayUtc(today.AddDays(-29));
        var end = clock.StartOfDayUtc(today.AddDays(1));
        var scoped = db.Shipments.AsNoTracking().Where(s => s.BranchId == id);
        var booked = await scoped.CountAsync(s => s.BookedUtc >= start && s.BookedUtc < end, ct);
        var delivered = await scoped.CountAsync(s => s.DeliveredUtc >= start && s.DeliveredUtc < end, ct);
        var active = await scoped.CountAsync(ShipmentQueries.Active(), ct);
        var delayed = await scoped.CountAsync(ShipmentQueries.Delayed(today), ct);
        var sla = await scoped.Where(s => s.DeliveredUtc >= start && s.DeliveredUtc < end && s.ExpectedDeliveryDate != null)
            .Select(s => new { Expected = s.ExpectedDeliveryDate!.Value, Delivered = s.DeliveredUtc!.Value }).ToListAsync(ct);
        var averageMinutes = await scoped.Where(s => s.DeliveredUtc >= start && s.DeliveredUtc < end)
            .Select(s => (double?)EF.Functions.DateDiffMinute(s.BookedUtc, s.DeliveredUtc!.Value)).AverageAsync(ct);

        var performance = new BranchPerformanceDto(id, branch.Code, branch.Name, booked, delivered, active, delayed,
            sla.Count == 0 ? null : Math.Round(100d * sla.Count(x => clock.LocalDate(x.Delivered) <= x.Expected) / sla.Count, 1));
        return new BranchDetailsDto(branch, staff, statusCounts, performance, averageMinutes is { } m ? Math.Round(m / 60d, 1) : null);
    }

    public async Task<List<StaffDto>> StaffAsync(string? search, string? role, Guid? branchId, CancellationToken ct)
    {
        var q = db.Users.AsNoTracking();
        if (branchId is { } b) q = q.Where(u => u.BranchId == b);
        if (!string.IsNullOrWhiteSpace(role))
            q = q.Where(u => db.UserRoles.Any(ur => ur.UserId == u.Id && db.Roles.Any(r => r.Id == ur.RoleId && r.Name == role)));
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            q = q.Where(u => u.DisplayName.Contains(term) || (u.Email != null && u.Email.Contains(term)));
        }

        var now = DateTimeOffset.UtcNow;
        var rows = await q.OrderBy(u => u.DisplayName).Select(u => new
        {
            u.Id, u.DisplayName, u.Email, u.BranchId,
            BranchName = u.Branch == null ? null : u.Branch.Name,
            BranchCode = u.Branch == null ? null : u.Branch.Code,
            Locked = u.LockoutEnd != null && u.LockoutEnd > now,
            u.TwoFactorEnabled,
            Roles = db.UserRoles.Where(ur => ur.UserId == u.Id).Join(db.Roles, ur => ur.RoleId, r => r.Id, (ur, r) => r.Name!).ToList(),
        }).AsSplitQuery().ToListAsync(ct);

        // Open work per person in one grouped query over open shipments. A correlated count per row with
        // "pickup staff = u OR agent = u" could not use either index and took about a second at 200,000 shipments.
        var open = db.ShipmentAssignments.AsNoTracking().Where(a =>
            a.Shipment.Status != ShipmentStatus.Delivered && a.Shipment.Status != ShipmentStatus.Cancelled && a.Shipment.Status != ShipmentStatus.Returned);
        var work = await open.Where(a => a.PickupStaffId != null).Select(a => new { UserId = a.PickupStaffId!, a.ShipmentId })
            .Union(open.Where(a => a.DeliveryAgentId != null).Select(a => new { UserId = a.DeliveryAgentId!, a.ShipmentId }))
            .GroupBy(x => x.UserId).Select(g => new { g.Key, Count = g.Count() })
            .ToDictionaryAsync(x => x.Key, x => x.Count, ct);

        return rows.Select(u => new StaffDto(u.Id, u.DisplayName, u.Email ?? "", u.BranchName, u.Roles.OrderBy(r => r).ToArray(), u.Locked,
            u.BranchId, u.BranchCode, work.GetValueOrDefault(u.Id), u.TwoFactorEnabled)).ToList();
    }

    /// <summary>Non-terminal shipments on which the user is the pickup staff or delivery agent.</summary>
    public Task<int> ActiveAssignmentsAsync(string userId, CancellationToken ct) =>
        db.ShipmentAssignments.CountAsync(a => (a.PickupStaffId == userId || a.DeliveryAgentId == userId) &&
            a.Shipment.Status != ShipmentStatus.Delivered && a.Shipment.Status != ShipmentStatus.Cancelled && a.Shipment.Status != ShipmentStatus.Returned, ct);

    private async Task<Dictionary<Guid, List<string>>> ManagersAsync(Guid? onlyBranchId, CancellationToken ct)
    {
        var rows = await (from u in db.Users.AsNoTracking()
                          join ur in db.UserRoles on u.Id equals ur.UserId
                          join r in db.Roles on ur.RoleId equals r.Id
                          where r.Name == StaffRoles.BranchManager && u.BranchId != null && (onlyBranchId == null || u.BranchId == onlyBranchId)
                          orderby u.DisplayName
                          select new { BranchId = u.BranchId!.Value, u.DisplayName }).ToListAsync(ct);
        return rows.GroupBy(x => x.BranchId).ToDictionary(g => g.Key, g => g.Select(x => x.DisplayName).ToList());
    }
}
