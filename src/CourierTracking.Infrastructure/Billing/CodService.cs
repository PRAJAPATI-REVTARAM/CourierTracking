using CourierTracking.Application.Common;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Billing;

/// <summary>
/// Cash-on-delivery reconciliation. A collection is created when a delivery is confirmed with cash collected. The branch
/// manager confirms the agent handed the cash in (Deposited); an administrator records the payout to the sender (Remitted).
/// Bulk actions are all-or-nothing, so a partly applied batch never has to be untangled.
/// </summary>
public sealed class CodService(AppDbContext db)
{
    public const int MaxBatch = 200;

    public static bool CanView(OperatorScope s) => s.IsAdmin || (s.IsBranchManager && s.BranchActive && s.BranchId.HasValue);

    public async Task<CodListDto> ListAsync(OperatorScope scope, string? status, string? q, Guid? branchId, int page, int pageSize, CancellationToken ct)
    {
        if (!CanView(scope)) throw new ForbiddenOperationException("Only branch managers and administrators can see cash-on-delivery collections.");
        (page, pageSize) = (Math.Max(1, page), Math.Clamp(pageSize, 1, BillingQueries.MaxPageSize));
        var branch = scope.IsAdmin ? branchId : scope.BranchId;
        var scoped = db.CodCollections.AsNoTracking().Where(c => branch == null || c.BranchId == branch);
        var totals = await scoped.GroupBy(c => c.Status).Select(g => new { g.Key, Count = g.Count(), Sum = g.Sum(c => c.Amount) }).ToListAsync(ct);
        (decimal Sum, int Count) Of(CodStatus s) => totals.Where(t => t.Key == s).Select(t => (t.Sum, t.Count)).SingleOrDefault();
        var summary = new CodSummaryDto(Of(CodStatus.Collected).Sum, Of(CodStatus.Collected).Count, Of(CodStatus.Deposited).Sum, Of(CodStatus.Deposited).Count,
            Of(CodStatus.Remitted).Sum, Of(CodStatus.Remitted).Count);

        var query = scoped;
        if (!string.IsNullOrWhiteSpace(status))
        {
            var wanted = BillingText.Parse<CodStatus>(status, "Unknown status filter.");
            query = query.Where(c => c.Status == wanted);
        }
        if (!string.IsNullOrWhiteSpace(q))
        {
            var term = q.Trim();
            query = query.Where(c => db.Shipments.Any(s => s.Id == c.ShipmentId && (s.TrackingNumber.Contains(term) || s.Sender.Name.Contains(term))) ||
                                     (c.RemittanceReference != null && c.RemittanceReference.Contains(term)));
        }
        var total = await query.CountAsync(ct);
        var items = await query.OrderBy(c => c.Status).ThenBy(c => c.CollectedUtc).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(c => new CodCollectionDto(c.Id, c.ShipmentId,
                db.Shipments.Where(s => s.Id == c.ShipmentId).Select(s => s.TrackingNumber).First(), c.Amount, c.CollectedUtc,
                db.Users.Where(u => u.Id == c.CollectedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
                db.Branches.Where(b => b.Id == c.BranchId).Select(b => b.Code).FirstOrDefault(), c.Status.ToString(), c.DepositedUtc,
                db.Users.Where(u => u.Id == c.DepositedByUserId).Select(u => u.DisplayName).FirstOrDefault(), c.RemittedUtc, c.RemittanceReference,
                db.Shipments.Where(s => s.Id == c.ShipmentId).Select(s => s.Sender.Name).First()))
            .ToListAsync(ct);
        return new CodListDto(summary, new PagedResult<CodCollectionDto>(total, page, pageSize, items));
    }

    /// <summary>The branch confirms the agent handed the cash in.</summary>
    public async Task<int> DepositAsync(CodDepositRequest r, OperatorScope scope, CancellationToken ct)
    {
        var items = await LoadAsync(r.Ids, ct);
        foreach (var c in items)
        {
            if (!scope.CanRunBranch(c.BranchId ?? Guid.Empty)) throw new ForbiddenOperationException("You can confirm cash only for your own branch.");
            c.Deposit(scope.UserId);
        }
        await BillingText.SaveAsync(db, "Some of these collections were updated by someone else. Reload and try again.", ct);
        return items.Count;
    }

    /// <summary>An administrator records the payout to the sender, with the bank or UPI reference.</summary>
    public async Task<int> RemitAsync(CodRemitRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.IsAdmin) throw new ForbiddenOperationException("Only administrators can record payouts to senders.");
        var items = await LoadAsync(r.Ids, ct);
        foreach (var c in items) c.Remit(r.Reference, scope.UserId);
        await BillingText.SaveAsync(db, "Some of these collections were updated by someone else. Reload and try again.", ct);
        return items.Count;
    }

    private async Task<List<CodCollection>> LoadAsync(List<Guid>? ids, CancellationToken ct)
    {
        var wanted = (ids ?? []).Distinct().ToList();
        if (wanted.Count == 0) throw new DomainValidationException("Choose at least one collection.");
        if (wanted.Count > MaxBatch) throw new DomainValidationException($"Choose at most {MaxBatch} collections at a time.");
        var items = await db.CodCollections.Where(c => wanted.Contains(c.Id)).ToListAsync(ct);
        if (items.Count != wanted.Count) throw new KeyNotFoundException("One or more collections were not found.");
        return items;
    }
}
