using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>Country/state/city masters used by cascading location selectors (unchanged from earlier phases, moved here).</summary>
public static class LocationEndpoints
{
    public static RouteGroupBuilder MapLocationEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/locations/countries", async (AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.Countries.AsNoTracking().Where(x => x.IsActive).OrderBy(x => x.Name).Select(x => new CountryDto(x.Id, x.Name, x.Iso2Code)).ToListAsync(ct)));
        ops.MapGet("/locations/states", async (Guid countryId, AppDbContext db, CancellationToken ct) =>
            Results.Ok(await db.States.AsNoTracking().Where(x => x.CountryId == countryId && x.IsActive).OrderBy(x => x.Name).Select(x => new StateDto(x.Id, x.CountryId, x.Name, x.Code)).ToListAsync(ct)));
        ops.MapGet("/locations/cities", async (AppDbContext db, CancellationToken ct, Guid? stateId = null, bool includeInactive = false) =>
            Results.Ok(await db.Cities.AsNoTracking().Where(x => (includeInactive || x.IsActive) && (!stateId.HasValue || x.StateId == stateId)).OrderBy(x => x.Name)
                .Select(x => new CityDto(x.Id, x.StateId, x.State.CountryId, x.Name, x.PostalCode, x.IsActive, x.State.Name, x.State.Country.Name)).ToListAsync(ct)));
        ops.MapPost("/locations/cities", async (CreateCityRequest r, AppDbContext db, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r.Name) || r.Name.Trim().Length > 120) return EndpointResults.Invalid(nameof(r.Name), "Enter a city name of up to 120 characters.");
            if (!await db.States.AnyAsync(x => x.Id == r.StateId && x.IsActive, ct)) return EndpointResults.Invalid(nameof(r.StateId), "Select an active state.");
            if (await db.Cities.AnyAsync(x => x.StateId == r.StateId && x.Name.ToLower() == r.Name.Trim().ToLower(), ct)) return EndpointResults.Conflict("City already exists.");
            var c = new City { StateId = r.StateId, Name = r.Name.Trim(), PostalCode = string.IsNullOrWhiteSpace(r.PostalCode) ? null : r.PostalCode.Trim() };
            db.Cities.Add(c);
            await db.SaveChangesAsync(ct);
            return Results.Created($"/api/v1/locations/cities?stateId={c.StateId}", c.Id);
        }).RequireAuthorization(ApiPolicies.OrgManage);
        ops.MapPatch("/locations/cities/{id:guid}/active", async (Guid id, bool active, AppDbContext db, CancellationToken ct) =>
        {
            var c = await db.Cities.FindAsync([id], ct);
            if (c is null) return EndpointResults.NotFound("City not found.");
            c.IsActive = active;
            await db.SaveChangesAsync(ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.OrgManage);
        return ops;
    }
}
