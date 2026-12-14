using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Api.Middleware;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Customers;
using CourierTracking.Infrastructure.Queries;

namespace CourierTracking.Api.Endpoints;

/// <summary>
/// Phase 11 customer accounts (§10): profiles, addresses, credit terms, contract rates, status and activity history.
/// The role policy admits administrators, branch managers and staff; <see cref="CustomerScope"/> then limits each caller to
/// their branch's and company-wide accounts (others read as not found) and reserves money terms for administrators.
/// </summary>
public static class CustomerEndpoints
{
    public static RouteGroupBuilder MapCustomerEndpoints(this RouteGroupBuilder ops)
    {
        var g = ops.MapGroup("/customers").RequireAuthorization(ApiPolicies.CustomersView).WithTags("Customers");

        g.MapGet("", async (CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? q = null, string? type = null,
            string? status = null, Guid? branchId = null, int page = 1, int pageSize = 25) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.ListAsync(scope, q, type, status, branchId, page, pageSize, ct));
        }).WithSummary("Customer accounts (status: Active, OnHold, Closed or all; open accounts by default). branchId=00000000-0000-0000-0000-000000000000 lists company-wide accounts.");

        g.MapGet("/lookup", async (CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? q = null, int take = 10) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.LookupAsync(scope, q, take, ct));
        }).WithSummary("Open accounts for the booking form, with the default sender details and available credit.");

        g.MapPost("", async (CustomerFormRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var customer = await service.CreateAsync(r, scope, ct);
            return TypedResults.Created($"/api/v1/customers/{customer.Id}", await queries.DetailsAsync(customer.Id, scope, ct));
        }).AddEndpointFilter<IdempotencyFilter>().WithSummary("Open an account. Staff and branch managers open accounts for their own branch.");

        g.MapGet("/{id:guid}", async (Guid id, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.DetailsAsync(id, scope, ct));
        }).WithSummary("The account with its addresses, contract rates, credit position and what the caller may change.");

        g.MapPut("/{id:guid}", (Guid id, CustomerFormRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.UpdateProfileAsync(id, r, scope, ct)))
            .WithSummary("Change the profile (send rowVersion). Administrators may also move the account to another branch.");

        g.MapPut("/{id:guid}/terms", (Guid id, CustomerTermsRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.SetTermsAsync(id, r, scope, ct)))
            .WithSummary("Administrators: credit limit (0 = pays as they book), payment terms and freight discount.");

        g.MapPut("/{id:guid}/status", (Guid id, CustomerStatusRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.SetStatusAsync(id, r, scope, ct)))
            .WithSummary("Put on hold or release (administrators and the home branch's manager); close or reopen (administrators).");

        g.MapPost("/{id:guid}/addresses", async (Guid id, CustomerAddressRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.AddAddressAsync(id, r, scope, ct);
            return TypedResults.Ok(await queries.DetailsAsync(id, scope, ct));
        });
        g.MapPut("/{id:guid}/addresses/{addressId:guid}", (Guid id, Guid addressId, CustomerAddressRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.UpdateAddressAsync(id, addressId, r, scope, ct)));
        g.MapDelete("/{id:guid}/addresses/{addressId:guid}", (Guid id, Guid addressId, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.RemoveAddressAsync(id, addressId, scope, ct)));

        g.MapPut("/{id:guid}/rates", (Guid id, CustomerRateRequest r, CustomerService service, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
            Change(id, db, user, queries, ct, scope => service.SetRateAsync(id, r, scope, ct)))
            .WithSummary("Administrators: add or change the contract rate for a service and zone. Applies to bookings priced from now on.");

        g.MapGet("/{id:guid}/activity", async (Guid id, CustomerQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, int take = 50) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.ActivityAsync(id, scope, take, ct));
        }).WithSummary("Account changes and notes, with the bookings, invoices and payments the caller can see, newest first.");
        g.MapPost("/{id:guid}/notes", async (Guid id, CustomerNoteRequest r, CustomerService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.AddNoteAsync(id, r, scope, ct);
            return Results.NoContent();
        }).WithSummary("Add a note to the account's history (calls, agreements, complaints).");

        return ops;
    }

    private static async Task<IResult> Change(Guid id, AppDbContext db, ClaimsPrincipal user, CustomerQueries queries, CancellationToken ct, Func<OperatorScope, Task> change)
    {
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        await change(scope); // rule failures become 403/404/409/400 ProblemDetails in ApiExceptionHandler
        return TypedResults.Ok(await queries.DetailsAsync(id, scope, ct));
    }
}
