using CourierTracking.Api.Middleware;
using CourierTracking.Infrastructure.Auditing;
using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Billing;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>
/// Phase 7 billing API: settings and rate cards (administrators), quotes, shipment charges, invoices with payments, refunds
/// and adjustments, COD reconciliation and dashboard billing figures. Role policies gate each endpoint; branch isolation is
/// applied by the services (other branches' records read as not found).
/// </summary>
public static class BillingEndpoints
{
    public static RouteGroupBuilder MapBillingEndpoints(this RouteGroupBuilder ops)
    {
        // ------------------------------------------------------------ settings and rate cards
        ops.MapGet("/billing/settings", (BillingAdminService admin, CancellationToken ct) => admin.SettingsAsync(ct))
            .RequireAuthorization(ApiPolicies.BillingConfigure).WithSummary("Tax, surcharges, COD fee and the company's invoice details.");
        ops.MapPut("/billing/settings", async (UpdateBillingSettingsRequest r, BillingAdminService admin, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await admin.SaveSettingsAsync(r, UserId(user), ct);
            return TypedResults.Ok(await admin.SettingsAsync(ct));
        }).RequireAuthorization(ApiPolicies.BillingConfigure).WithSummary("Update billing settings. New rates apply to bookings priced from now on.");

        ops.MapGet("/billing/rate-cards", (BillingAdminService admin, CancellationToken ct) => admin.RateCardsAsync(ct))
            .RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("Rate cards by service and zone.");
        ops.MapPost("/billing/rate-cards", async (SaveRateCardRequest r, BillingAdminService admin, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var id = await admin.CreateRateCardAsync(r, UserId(user), ct);
            return TypedResults.Created($"/api/v1/billing/rate-cards/{id}", (await admin.RateCardsAsync(ct)).Single(c => c.Id == id));
        }).RequireAuthorization(ApiPolicies.BillingConfigure);
        ops.MapPut("/billing/rate-cards/{id:guid}", async (Guid id, SaveRateCardRequest r, BillingAdminService admin, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await admin.UpdateRateCardAsync(id, r, UserId(user), ct);
            return TypedResults.Ok((await admin.RateCardsAsync(ct)).Single(c => c.Id == id));
        }).RequireAuthorization(ApiPolicies.BillingConfigure);

        ops.MapPost("/billing/quote", (QuoteRequest r, PricingService pricing, CancellationToken ct) => pricing.QuoteAsync(r, ct))
            .RequireAuthorization(ApiPolicies.ShipmentCreate).WithSummary("Price a prospective booking (nothing is saved).");

        // ------------------------------------------------------------ shipment charges
        ops.MapGet("/shipments/{id:guid}/charges", async (Guid id, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return await queries.ChargesAsync(id, scope, ct) is { } dto ? Results.Ok(dto) : EndpointResults.NotFound("Shipment not found.");
        }).RequireAuthorization(ApiPolicies.BillingView).WithSummary("The shipment's charges, tax and invoice, for its booking branch.");
        ops.MapPut("/shipments/{id:guid}/charges", async (Guid id, AdjustChargesRequest r, InvoiceService invoices, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await invoices.AdjustAsync(id, r, scope, ct);
            return TypedResults.Ok(await queries.ChargesAsync(id, scope, ct));
        }).RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("Set additional charges and discount, each with a reason.");
        ops.MapPost("/shipments/{id:guid}/charges/reprice", async (Guid id, InvoiceService invoices, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await invoices.RepriceAsync(id, scope, ct);
            return TypedResults.Ok(await queries.ChargesAsync(id, scope, ct));
        }).RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("Recalculate from the current rate card and settings, keeping manual adjustments.");

        // ------------------------------------------------------------ invoices
        ops.MapGet("/invoices", async (BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? status = null, string? q = null,
            DateOnly? from = null, DateOnly? to = null, Guid? branchId = null, int page = 1, int pageSize = 25, Guid? customerId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.ListAsync(scope, status, q, from, to, branchId, page, pageSize, ct, customerId));
        }).RequireAuthorization(ApiPolicies.BillingView).WithSummary("Invoices (status: open, overdue, Issued, PartiallyPaid, Paid, Void).");
        ops.MapGet("/invoices/export", async (BillingQueries queries, AppDbContext db, OperationsClock clock, ClaimsPrincipal user, AuditTrail trail, CancellationToken ct, string? status = null,
            string? q = null, DateOnly? from = null, DateOnly? to = null, Guid? branchId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var content = await queries.ExportCsvAsync(scope, status, q, from, to, branchId, ct);
            await trail.SecurityAsync(AuditActions.Exported, null, null, "Invoice export", entityType: "Invoice", ct: ct);
            return Results.File(content, "text/csv", $"invoices-{clock.Today:yyyyMMdd}.csv");
        }).RequireAuthorization(ApiPolicies.BillingView).WithSummary("CSV export of the filtered invoices (up to 10,000), for accounts and tax filing.");
        ops.MapGet("/invoices/uninvoiced", async (BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? q = null, Guid? branchId = null, Guid? customerId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.UninvoicedAsync(scope, q, branchId, ct, customerId));
        }).RequireAuthorization(ApiPolicies.BillingView).WithSummary("Priced shipments not yet on an invoice (up to 200).");
        ops.MapPost("/invoices", async (CreateInvoiceRequest r, InvoiceService invoices, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var id = await invoices.CreateAsync(r, scope, ct);
            return TypedResults.Created($"/api/v1/invoices/{id}", await queries.GetAsync(id, scope, ct));
        }).AddEndpointFilter<IdempotencyFilter>().RequireAuthorization(ApiPolicies.BillingView).WithSummary("Issue an invoice for priced shipments of one branch and one customer.");
        ops.MapGet("/invoices/{id:guid}", async (Guid id, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.GetAsync(id, scope, ct));
        }).RequireAuthorization(ApiPolicies.BillingView);
        ops.MapPost("/invoices/{id:guid}/payments", async (Guid id, RecordPaymentRequest r, InvoiceService invoices, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await invoices.RecordAsync(id, r, scope, ct);
            return TypedResults.Ok(await queries.GetAsync(id, scope, ct));
        }).RequireAuthorization(ApiPolicies.BillingView).WithSummary("Record a payment (staff), refund or adjustment (managers). Send a new IdempotencyKey per action; retries with the same key are not recorded twice.");
        ops.MapPost("/invoices/{id:guid}/void", async (Guid id, VoidInvoiceRequest r, InvoiceService invoices, BillingQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await invoices.VoidAsync(id, r, scope, ct);
            return TypedResults.Ok(await queries.GetAsync(id, scope, ct));
        }).RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("Void an invoice with no money held. Its shipments can then be repriced or invoiced again.");

        // ------------------------------------------------------------ cash on delivery
        ops.MapGet("/cod", async (CodService cod, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? status = null, string? q = null, Guid? branchId = null,
            int page = 1, int pageSize = 50) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await cod.ListAsync(scope, status, q, branchId, page, pageSize, ct));
        }).RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("COD collections: with agents (Collected), at the branch (Deposited), paid to senders (Remitted).");
        ops.MapPost("/cod/deposit", async (CodDepositRequest r, CodService cod, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(new BulkResultDto(await cod.DepositAsync(r, scope, ct)));
        }).RequireAuthorization(ApiPolicies.BillingApprove).WithSummary("Confirm agents handed the cash in at the branch (all or nothing).");
        ops.MapPost("/cod/remit", async (CodRemitRequest r, CodService cod, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(new BulkResultDto(await cod.RemitAsync(r, scope, ct)));
        }).RequireAuthorization(ApiPolicies.BillingConfigure).WithSummary("Record the payout of deposited cash to senders, with the payment reference (all or nothing).");

        // ------------------------------------------------------------ dashboard
        ops.MapGet("/dashboard/billing", async (BillingQueries queries, OperationsClock clock, AppDbContext db, ClaimsPrincipal user, CancellationToken ct,
            string? period = null, DateOnly? from = null, DateOnly? to = null, Guid? branchId = null) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!scope.CanViewDashboard) return Results.Forbid();
            if (!DashboardPeriods.TryResolve(period, from, to, clock, out var range, out var error)) return EndpointResults.Invalid("period", error!);
            return TypedResults.Ok(await queries.KpisAsync(range, scope.IsAdmin ? branchId : scope.ManagedBranchId, ct));
        }).RequireAuthorization(ApiPolicies.DashboardView).WithSummary("Invoiced and collected in the period; outstanding, overdue, COD held and unbilled now.");

        return ops;
    }

    internal static string UserId(ClaimsPrincipal user) => user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub") ?? "";
}
