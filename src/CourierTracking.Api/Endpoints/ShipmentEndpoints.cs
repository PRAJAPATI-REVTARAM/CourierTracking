using CourierTracking.Api.Middleware;
using CourierTracking.Infrastructure.Auditing;
using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Shipments;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Delivery;
using CourierTracking.Infrastructure.Customers;
using CourierTracking.Infrastructure.Queries;
using FluentValidation;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>Shipment booking, editing, cancellation, listing/export and the pickup-to-delivery operations.</summary>
public static class ShipmentEndpoints
{
    public static RouteGroupBuilder MapShipmentEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/shipments", ListAsync).WithSummary("Search, filter, sort and page shipments visible to the caller.");
        ops.MapGet("/shipments/export", ExportAsync).WithSummary("CSV export of the filtered (or selected) shipments, up to 10,000 rows.")
            .Produces(StatusCodes.Status200OK, contentType: "text/csv");
        ops.MapGet("/shipments/{id:guid}", GetAsync).WithSummary("Full shipment details for staff, with permitted actions.");
        ops.MapPost("/shipments", CreateAsync).RequireAuthorization(ApiPolicies.ShipmentCreate).AddEndpointFilter<IdempotencyFilter>().WithSummary("Book a shipment and allocate its tracking number.");
        ops.MapPut("/shipments/{id:guid}", UpdateAsync).RequireAuthorization(ApiPolicies.ShipmentCreate).WithSummary("Edit booking details (optimistic concurrency via rowVersion).");
        ops.MapPost("/shipments/{id:guid}/cancel", CancelAsync).RequireAuthorization(ApiPolicies.ShipmentCancel).WithSummary("Cancel a shipment with an internal reason.");

        ops.MapPut("/shipments/{id:guid}/assignment", async (Guid id, AssignShipmentRequest r, ShipmentWriter writer, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        {
            var (denied, scope) = await OperateAsync(id, user, db, ct);
            if (denied is not null) return denied;
            var handling = await db.Shipments.Where(x => x.Id == id).Select(x => x.HandlingBranchId).SingleAsync(ct);
            await writer.AssignOperationsAsync(id, r.PickupStaffId, r.DeliveryAgentId, r.PickupScheduledUtc, new EventActor(scope.UserId, handling), ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.AssignmentManage);

        ops.MapPut("/shipments/{id:guid}/branch", UpdateBranchAsync).RequireAuthorization(ApiPolicies.AssignmentManage);

        // Pickup
        MapOperation<ShipmentTransitionRequest>(ops, "pickup", ApiPolicies.PickupRecord, (o, id, r, s, ct) => o.ConfirmPickupAsync(id, r.Location, r.Description, s, ct))
            .WithSummary("Confirm collection from the sender (idempotent).");
        MapOperation<PickupFailureRequest>(ops, "pickup-failed", ApiPolicies.PickupRecord, (o, id, r, s, ct) => o.RecordPickupFailureAsync(id, r, s, ct))
            .WithSummary("Record an unsuccessful pickup visit with a reason.");

        // Movement without a manifest (same-branch delivery) and origin hub receipt
        MapOperation<ShipmentTransitionRequest>(ops, "receive", ApiPolicies.HubOperations, (o, id, r, s, ct) => o.ReceiveAtOriginAsync(id, r.Location, s, ct))
            .WithSummary("Scan a picked-up shipment in at the origin hub.");
        MapOperation<ShipmentTransitionRequest>(ops, "dispatch", ApiPolicies.DispatchRecord, (o, id, r, s, ct) => o.DispatchAsync(id, r.Location, r.Description, s, ct))
            .WithSummary("Dispatch for delivery by the same branch. Shipments for another branch go on a manifest.");

        // Delivery
        MapOperation<ShipmentTransitionRequest>(ops, "out-for-delivery", ApiPolicies.DeliveryManage, (o, id, r, s, ct) => o.StartDeliveryAsync(id, r.Location, r.Description, s, ct))
            .WithSummary("Send out with the assigned agent; opens a delivery attempt and issues a delivery code when required.");
        MapOperation<ShipmentTransitionRequest>(ops, "retry-delivery", ApiPolicies.DeliveryManage, (o, id, r, s, ct) => o.StartDeliveryAsync(id, r.Location, r.Description, s, ct))
            .WithSummary("Start another delivery attempt after a failed one (up to Delivery:MaxDeliveryAttempts).");
        MapOperation<DeliveryFailureRequest>(ops, "failed-delivery", ApiPolicies.DeliveryManage, (o, id, r, s, ct) => o.RecordDeliveryFailureAsync(id, r, s, ct))
            .WithSummary("Close the open attempt as failed with a reason and optional next attempt date.");
        ops.MapPost("/shipments/{id:guid}/otp/resend", async (Guid id, ShipmentOperations o, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        {
            var (denied, scope) = await OperateAsync(id, user, db, ct);
            if (denied is not null) return denied;
            await o.ResendOtpAsync(id, scope, ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.DeliveryManage).WithSummary("Send a new delivery code to the recipient.");
        MapOperation<PodRequest>(ops, "pod", ApiPolicies.PodRecord, (o, id, r, s, ct) => o.DeliverAsync(id, r, s, ct))
            .WithSummary("Confirm delivery with proof (recipient, code, signature, photos, COD).");

        // Exceptions and returns
        MapOperation<HoldRequest>(ops, "hold", ApiPolicies.HubOperations, (o, id, r, s, ct) => o.PlaceOnHoldAsync(id, r, s, ct))
            .WithSummary("Raise an exception: OnHold, AddressIssue, Damaged or Lost.");
        MapOperation<ResumeRequest>(ops, "resume", ApiPolicies.HubOperations, (o, id, r, s, ct) => o.ResumeAsync(id, r, s, ct))
            .WithSummary("Resolve the open exception and restore the previous status.");
        MapOperation<ReturnRequest>(ops, "return", ApiPolicies.HubOperations, (o, id, r, s, ct) => o.InitiateReturnAsync(id, r, s, ct))
            .WithSummary("Start a return to origin.");
        MapOperation<CompleteReturnRequest>(ops, "return-complete", ApiPolicies.HubOperations, (o, id, r, s, ct) => o.CompleteReturnAsync(id, r, s, ct))
            .WithSummary("Hand a returned shipment back to the sender at its origin branch.");

        ops.MapPodFileEndpoints();
        return ops;
    }

    private static RouteHandlerBuilder MapOperation<TRequest>(RouteGroupBuilder ops, string action, string policy,
        Func<ShipmentOperations, Guid, TRequest, OperatorScope, CancellationToken, Task> run) =>
        ops.MapPost($"/shipments/{{id:guid}}/{action}", async (Guid id, TRequest r, ShipmentOperations operations, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        {
            if (r is null) return EndpointResults.Invalid("body", "A request body is required.");
            var (denied, scope) = await OperateAsync(id, user, db, ct);
            if (denied is not null) return denied;
            await run(operations, id, r, scope, ct); // rule failures become 409/400 ProblemDetails in ApiExceptionHandler
            return Results.NoContent();
        }).RequireAuthorization(policy);

    private static async Task<IResult> ListAsync(ShipmentQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct,
        string? search = null, string? status = null, Guid? branchId = null, string? serviceType = null, string? from = null, string? to = null,
        bool? delayed = null, string? sort = null, bool? descending = null, int page = 1, int pageSize = 20, Guid? customerId = null)
    {
        var query = new ShipmentListQuery { Search = search, Status = status, BranchId = branchId, ServiceType = serviceType, From = from, To = to, Delayed = delayed, Sort = sort, Descending = descending, CustomerId = customerId };
        if (!ShipmentFilter.TryParse(query, out var filter, out var errors)) return TypedResults.ValidationProblem(errors);
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        return TypedResults.Ok(await queries.ListAsync(scope, filter, page, pageSize, ct));
    }

    private static async Task<IResult> ExportAsync(ShipmentQueries queries, AppDbContext db, ClaimsPrincipal user, OperationsClock clock, AuditTrail trail, CancellationToken ct,
        string? search = null, string? status = null, Guid? branchId = null, string? serviceType = null, string? from = null, string? to = null,
        bool? delayed = null, string? sort = null, bool? descending = null, Guid[]? ids = null, Guid? customerId = null)
    {
        var query = new ShipmentListQuery { Search = search, Status = status, BranchId = branchId, ServiceType = serviceType, From = from, To = to, Delayed = delayed, Sort = sort, Descending = descending, CustomerId = customerId };
        if (!ShipmentFilter.TryParse(query, out var filter, out var errors)) return TypedResults.ValidationProblem(errors);
        if (ids is { Length: > 500 }) return EndpointResults.Invalid("ids", "Select at most 500 shipments to export.");
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        var export = await queries.ExportCsvAsync(scope, filter, ids, ct);
        if (export is null) return EndpointResults.BadRequest($"More than {ShipmentQueries.MaxExportRows:N0} shipments match. Narrow the filters and export again.");

        // Exports contain personal data: record who exported how much (never the data itself).
        await trail.SecurityAsync(AuditActions.Exported, null, null, $"Shipment export: {export.Value.Rows} rows", entityType: "Shipment", ct: ct);
        return Results.File(export.Value.Content, "text/csv; charset=utf-8", $"shipments-{clock.Today:yyyy-MM-dd}.csv");
    }

    private static async Task<IResult> GetAsync(Guid id, ShipmentQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (!await db.Shipments.AnyAsync(x => x.Id == id, ct)) return EndpointResults.NotFound("Shipment not found.");
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        if (!await scope.Visible(db.Shipments, db).AnyAsync(x => x.Id == id, ct)) return Results.Forbid();
        return TypedResults.Ok(await queries.DetailsAsync(id, ct));
    }

    private static async Task<IResult> CreateAsync(ShipmentFormRequest r, IValidator<ShipmentFormRequest> validator, ShipmentWriter writer, ShipmentPolicy policy,
        OperationsClock clock, AppDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
        if (r.ExpectedDeliveryDate < clock.Today) return EndpointResults.Invalid(nameof(r.ExpectedDeliveryDate), "The expected delivery date cannot be in the past.");
        var route = await ResolveRouteAsync(db, r.OriginCityId, r.DestinationCityId, ct);
        if (route is null) return EndpointResults.Invalid(nameof(r.OriginCityId), "Select active origin and destination cities.");

        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        var branchId = scope.IsAdmin ? r.BranchId : scope.BranchId;
        if (!scope.IsAdmin && branchId is null) return EndpointResults.BadRequest("Your account is not assigned to a branch.");
        if (branchId.HasValue && !await db.Branches.AnyAsync(x => x.Id == branchId.Value && x.IsActive, ct))
            return EndpointResults.Invalid(nameof(r.BranchId), "Select an active branch.");

        if (r.CustomerId is { } customerId && await DenyCustomerAsync(customerId, scope, db, ct) is { } badCustomer) return badCustomer;

        var shipment = await writer.BookAsync(ShipmentFormMapper.ToDomain(r, route, policy.Weights), branchId, scope.UserId, r.CustomerId, ct);
        if (scope.IsStaff) await writer.AssignOperationsAsync(shipment.Id, scope.UserId, null, null, null, ct);
        return TypedResults.Created($"/api/v1/shipments/{shipment.Id}", new ShipmentListItemDto(shipment.Id, shipment.TrackingNumber, shipment.SenderName,
            shipment.ReceiverName, shipment.OriginCity, shipment.DestinationCity, shipment.Status.ToString(), shipment.BookedUtc, shipment.ServiceType.ToString(), shipment.ExpectedDeliveryDate));
    }

    private static async Task<IResult> UpdateAsync(Guid id, ShipmentFormRequest r, IValidator<ShipmentFormRequest> validator, ShipmentWriter writer, ShipmentPolicy policy,
        OperationsClock clock, AppDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (await validator.ValidateRequestAsync(r, ct) is { } invalid) return invalid;
        if (string.IsNullOrWhiteSpace(r.RowVersion)) return EndpointResults.Invalid(nameof(r.RowVersion), "Reload the shipment before editing it.");
        if (await DenyOperationAsync(id, user, db, ct) is { } denied) return denied;

        var current = await db.Shipments.AsNoTracking().Where(x => x.Id == id)
            .Select(x => new { x.ExpectedDeliveryDate, x.OriginCityId, x.DestinationCityId, x.OriginCity, x.DestinationCity }).SingleAsync(ct);
        if (r.ExpectedDeliveryDate != current.ExpectedDeliveryDate && r.ExpectedDeliveryDate < clock.Today)
            return EndpointResults.Invalid(nameof(r.ExpectedDeliveryDate), "The expected delivery date cannot be in the past.");

        // Unchanged cities keep their stored text, so renaming a city in the location masters is not treated as a route change.
        var route = r.OriginCityId == current.OriginCityId && r.DestinationCityId == current.DestinationCityId
            ? new ShipmentRoute(current.OriginCity, current.DestinationCity, current.OriginCityId, current.DestinationCityId)
            : await ResolveRouteAsync(db, r.OriginCityId, r.DestinationCityId, ct);
        if (route is null) return EndpointResults.Invalid(nameof(r.OriginCityId), "Select active origin and destination cities.");

        // The branch is changed through PUT /shipments/{id}/branch, which also clears staff of the previous branch.
        if (r.CustomerId is { } customerId && customerId != Guid.Empty)
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var linked = await db.Shipments.AsNoTracking().Where(x => x.Id == id).Select(x => x.CustomerId).SingleAsync(ct);
            if (linked != customerId && await DenyCustomerAsync(customerId, scope, db, ct) is { } badCustomer) return badCustomer;
        }
        await writer.UpdateDetailsAsync(id, ShipmentFormMapper.ToDomain(r, route, policy.Weights), r.RowVersion, policy.Editable, ct, r.CustomerId);
        return Results.NoContent();
    }

    /// <summary>A booking may be linked only to an account the caller can see (their branch's or a company-wide account).</summary>
    private static async Task<IResult?> DenyCustomerAsync(Guid customerId, OperatorScope scope, AppDbContext db, CancellationToken ct)
    {
        var home = await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => new { c.HomeBranchId }).SingleOrDefaultAsync(ct);
        return home is not null && scope.CanSee(home.HomeBranchId) ? null
            : EndpointResults.Invalid(nameof(ShipmentFormRequest.CustomerId), "Choose a customer account your branch manages.");
    }

    private static async Task<IResult> CancelAsync(Guid id, CancelShipmentRequest r, ShipmentWriter writer, ShipmentPolicy policy, AppDbContext db, ClaimsPrincipal user, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(r.Reason)) return EndpointResults.Invalid(nameof(r.Reason), "Enter a reason for cancelling.");
        if (r.Reason.Trim().Length > Shipment.MaxCancellationReasonLength) return EndpointResults.Invalid(nameof(r.Reason), $"Keep the reason under {Shipment.MaxCancellationReasonLength} characters.");
        if (await DenyOperationAsync(id, user, db, ct) is { } denied) return denied;
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        var handling = await db.Shipments.Where(x => x.Id == id).Select(x => x.HandlingBranchId).SingleAsync(ct);
        await writer.CancelAsync(id, r.Reason, r.RowVersion, policy.Cancellable, new EventActor(scope.UserId, handling), ct);
        return Results.NoContent();
    }

    private static async Task<IResult> UpdateBranchAsync(Guid id, UpdateShipmentBranchRequest request, AppDbContext db, ClaimsPrincipal principal, CancellationToken ct)
    {
        var shipment = await db.Shipments.SingleOrDefaultAsync(x => x.Id == id, ct);
        if (shipment is null) return EndpointResults.NotFound("Shipment not found.");

        // Admins can transfer a booked shipment to any active branch (or leave it unassigned). Branch managers can only
        // assign an unassigned shipment to their own active branch; they cannot move shipments out of another branch.
        var scope = await OperatorScope.ResolveAsync(principal, db, ct);
        if (!scope.IsAdmin && (!scope.BranchActive || scope.BranchId is not Guid managerBranchId || request.BranchId != managerBranchId ||
                               (shipment.BranchId.HasValue && shipment.BranchId != managerBranchId)))
            return Results.Forbid();

        if (request.BranchId.HasValue && !await db.Branches.AnyAsync(x => x.Id == request.BranchId.Value && x.IsActive, ct))
            return EndpointResults.BadRequest("The selected branch does not exist or is inactive.");
        if (shipment.BranchId == request.BranchId) return Results.NoContent();

        var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == id, ct);
        if (assignment is not null && (assignment.PickedUpUtc.HasValue || assignment.DispatchedUtc.HasValue || assignment.OutForDeliveryUtc.HasValue))
            return EndpointResults.Conflict("The branch cannot be changed after pickup or operational handover.");

        shipment.ChangeBranch(request.BranchId); // throws BusinessRuleException (409) unless Booked
        if (assignment is not null)
        {
            // Staff from the previous branch must never remain assigned after a branch change.
            assignment.PickupStaffId = null;
            assignment.DeliveryAgentId = null;
            assignment.PickupScheduledUtc = null;
            assignment.UpdatedUtc = DateTime.UtcNow;
        }
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { return EndpointResults.Conflict("This shipment was updated by another operator. Refresh and try again."); }
        return Results.NoContent();
    }

    /// <summary>404 if the shipment does not exist, 403 if the caller may not operate on it, otherwise null.</summary>
    private static async Task<IResult?> DenyOperationAsync(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct) =>
        (await OperateAsync(id, user, db, ct)).Denied;

    /// <summary>Resolves the caller's scope and checks they may operate on the shipment (custody and assignment).</summary>
    internal static async Task<(IResult? Denied, OperatorScope Scope)> OperateAsync(Guid id, ClaimsPrincipal user, AppDbContext db, CancellationToken ct)
    {
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        if (!await db.Shipments.AnyAsync(x => x.Id == id, ct)) return (EndpointResults.NotFound("Shipment not found."), scope);
        return (await scope.CanOperateAsync(id, db, ct) ? null : Results.Forbid(), scope);
    }

    private static async Task<ShipmentRoute?> ResolveRouteAsync(AppDbContext db, Guid originCityId, Guid destinationCityId, CancellationToken ct)
    {
        var cities = await db.Cities.AsNoTracking().Where(x => (x.Id == originCityId || x.Id == destinationCityId) && x.IsActive)
            .Select(x => new { x.Id, Text = x.Name + ", " + x.State.Name + ", " + x.State.Country.Name }).ToListAsync(ct);
        var origin = cities.FirstOrDefault(x => x.Id == originCityId)?.Text;
        var destination = cities.FirstOrDefault(x => x.Id == destinationCityId)?.Text;
        return origin is null || destination is null ? null : new ShipmentRoute(origin, destination, originCityId, destinationCityId);
    }
}
