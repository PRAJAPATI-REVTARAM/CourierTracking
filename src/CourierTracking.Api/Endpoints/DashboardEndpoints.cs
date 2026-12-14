using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

public static class DashboardEndpoints
{
    public static RouteGroupBuilder MapDashboardEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/dashboard", async (DashboardQueries dashboard, OperationsClock clock, AppDbContext db, ClaimsPrincipal user, CancellationToken ct,
            string? period = null, DateOnly? from = null, DateOnly? to = null, Guid? branchId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.CanViewDashboard) return Results.Forbid();
            // Administrators may look at one branch; branch managers always see their own branch only.
            var branch = scope.IsAdmin ? branchId : scope.ManagedBranchId;
            if (scope.IsAdmin && branchId is { } requested && !await db.Branches.AnyAsync(b => b.Id == requested, ct))
                return EndpointResults.NotFound("Branch not found.");
            if (!DashboardPeriods.TryResolve(period, from, to, clock, out var range, out var error))
                return EndpointResults.Invalid("period", error!);
            return TypedResults.Ok(await dashboard.GetAsync(range, branch, ct));
        }).RequireAuthorization(ApiPolicies.DashboardView)
          .WithSummary("KPIs and analytics for a period (today, yesterday, last7, last30 or custom from/to), scoped to the caller's branch for branch managers.");

        ops.MapGet("/dashboard/trends", async (TrendQueries trends, AppDbContext db, ClaimsPrincipal user, CancellationToken ct,
            int months = 12, Guid? branchId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.CanViewDashboard) return Results.Forbid();
            if (months is < 1 or > TrendQueries.MaxMonths) return EndpointResults.Invalid("months", $"Choose between 1 and {TrendQueries.MaxMonths} months.");
            if (scope.IsAdmin && branchId is { } requested && !await db.Branches.AnyAsync(b => b.Id == requested, ct))
                return EndpointResults.NotFound("Branch not found.");
            return TypedResults.Ok(await trends.MonthlyAsync(months, scope.IsAdmin ? branchId : scope.ManagedBranchId, ct));
        }).RequireAuthorization(ApiPolicies.DashboardView)
          .WithSummary("Month-by-month bookings, deliveries, delivery success, SLA compliance, invoiced and collected (business time zone).");
        return ops;
    }
}
