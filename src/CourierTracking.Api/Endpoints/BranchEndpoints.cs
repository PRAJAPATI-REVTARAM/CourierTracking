using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Queries;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

public static class BranchEndpoints
{
    public static RouteGroupBuilder MapBranchEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/branches", async (OrganizationQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (scope.IsAdmin) return TypedResults.Ok(await queries.BranchesAsync(null, ct));
            return TypedResults.Ok(scope.BranchId is Guid own ? await queries.BranchesAsync(own, ct) : []);
        }).RequireAuthorization(ApiPolicies.AssignmentManage);

        ops.MapGet("/branches/{id:guid}", async (Guid id, OrganizationQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.IsAdmin && scope.BranchId != id) return Results.Forbid();
            return await queries.BranchDetailsAsync(id, ct) is { } details ? TypedResults.Ok(details) : EndpointResults.NotFound("Branch not found.");
        }).RequireAuthorization(ApiPolicies.AssignmentManage).WithSummary("Branch profile, staff, inventory by status and 30-day performance.");

        ops.MapPost("/branches", async (CreateBranchRequest r, IValidator<CreateBranchRequest> validator, AppDbContext db, OrganizationQueries queries, CancellationToken ct) =>
        {
            if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
            var city = await CityAsync(db, r.CityId, ct);
            if (city is null) return EndpointResults.Invalid(nameof(r.CityId), "Select an active city.");
            var code = r.Code.Trim().ToUpperInvariant();
            if (await db.Branches.AnyAsync(x => x.Code == code, ct)) return EndpointResults.Conflict($"Branch code {code} already exists.");
            var branch = new Branch
            {
                Code = code, Name = r.Name.Trim(), Type = Enum.Parse<BranchType>(r.Type, true), City = city.Text, CityId = city.Id,
                Address = r.Address.Trim(), PostalCode = Clean(r.PostalCode) ?? city.PostalCode, ContactNumber = Clean(r.ContactNumber), OperatingHours = Clean(r.OperatingHours),
            };
            db.Branches.Add(branch);
            await db.SaveChangesAsync(ct);
            return TypedResults.Created($"/api/v1/branches/{branch.Id}", (await queries.BranchesAsync(branch.Id, ct)).Single());
        }).RequireAuthorization(ApiPolicies.OrgManage);

        ops.MapPut("/branches/{id:guid}", async (Guid id, UpdateBranchRequest r, IValidator<UpdateBranchRequest> validator, AppDbContext db, CancellationToken ct) =>
        {
            if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
            var branch = await db.Branches.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (branch is null) return EndpointResults.NotFound("Branch not found.");
            if (branch.CityId != r.CityId)
            {
                var city = await CityAsync(db, r.CityId, ct);
                if (city is null) return EndpointResults.Invalid(nameof(r.CityId), "Select an active city.");
                (branch.City, branch.CityId) = (city.Text, city.Id);
            }
            branch.Name = r.Name.Trim();
            branch.Type = Enum.Parse<BranchType>(r.Type, true);
            branch.Address = r.Address.Trim();
            branch.PostalCode = Clean(r.PostalCode);
            branch.ContactNumber = Clean(r.ContactNumber);
            branch.OperatingHours = Clean(r.OperatingHours);
            branch.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage).WithSummary("Edit a branch. The branch code cannot be changed.");

        ops.MapPatch("/branches/{id:guid}/active", async (Guid id, bool active, AppDbContext db, CancellationToken ct) =>
        {
            var branch = await db.Branches.SingleOrDefaultAsync(x => x.Id == id, ct);
            if (branch is null) return EndpointResults.NotFound("Branch not found.");
            if (!active)
            {
                // Staff of an inactive branch lose access to its shipments, so active work must be moved or finished first.
                // Both shipments booked there and shipments it currently holds count, as do manifests still moving to or from it.
                var open = await db.Shipments.CountAsync(s => (s.BranchId == id || s.HandlingBranchId == id) && s.Status != ShipmentStatus.Delivered &&
                                                              s.Status != ShipmentStatus.Cancelled && s.Status != ShipmentStatus.Returned, ct);
                if (open > 0) return EndpointResults.Conflict($"{branch.Code} still has {open} active shipment(s). Complete or transfer them before deactivating the branch.");
                var manifests = await db.DispatchManifests.CountAsync(m => (m.OriginBranchId == id || m.DestinationBranchId == id) &&
                                                                           (m.Status == ManifestStatus.Open || m.Status == ManifestStatus.Dispatched), ct);
                if (manifests > 0) return EndpointResults.Conflict($"{branch.Code} has {manifests} open or dispatched manifest(s). Close or cancel them before deactivating the branch.");
            }
            branch.IsActive = active;
            branch.UpdatedUtc = DateTime.UtcNow;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage);

        return ops;
    }

    private static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static Task<CityRow?> CityAsync(AppDbContext db, Guid cityId, CancellationToken ct) =>
        db.Cities.AsNoTracking().Where(x => x.Id == cityId && x.IsActive)
            .Select(x => new CityRow(x.Id, x.Name + ", " + x.State.Name + ", " + x.State.Country.Name, x.PostalCode)).SingleOrDefaultAsync(ct);

    private sealed record CityRow(Guid Id, string Text, string? PostalCode);
}
