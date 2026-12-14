using CourierTracking.Api.Middleware;
using System.Globalization;
using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Delivery;
using CourierTracking.Infrastructure.Queries;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CourierTracking.Api.Endpoints;

/// <summary>Phase 6: operations desks (queues, bulk pickup scheduling, delivery runs, run sheets), dispatch manifests and proof-of-delivery files.</summary>
public static class DeliveryEndpoints
{
    public static RouteGroupBuilder MapDeliveryEndpoints(this RouteGroupBuilder ops)
    {
        ops.MapGet("/operations/queue", async (string queue, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? search = null, Guid? branchId = null) =>
        {
            if (!DeliveryQueries.IsQueue(queue)) return EndpointResults.Invalid("queue", $"Use one of: {string.Join(", ", OperationQueues.All)}.");
            if (search?.Length > 100) return EndpointResults.Invalid("search", "Search text is limited to 100 characters.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.QueueAsync(scope, queue, search, branchId, ct));
        }).WithSummary("Pickup and delivery desk queues for the caller's branch (custody-based).");

        ops.MapPost("/operations/pickups/schedule", async (SchedulePickupsRequest r, ShipmentOperations operations, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (r is null || string.IsNullOrWhiteSpace(r.PickupStaffId)) return EndpointResults.Invalid(nameof(r.PickupStaffId), "Choose the pickup staff.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(new BulkResultDto(await operations.SchedulePickupsAsync(r, scope, ct)));
        }).RequireAuthorization(ApiPolicies.AssignmentManage).WithSummary("Assign pickup staff and a time to several bookings.");

        ops.MapPost("/operations/deliveries/start-run", async (StartRunRequest r, ShipmentOperations operations, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (r is null) return EndpointResults.Invalid("body", "A request body is required.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await operations.StartRunAsync(r, scope, ct));
        }).RequireAuthorization(ApiPolicies.AssignmentManage).WithSummary("Assign an agent and send the selected shipments out for delivery, all or nothing.");

        ops.MapGet("/operations/run-sheet", async (string agentId, DeliveryQueries queries, OperationsClock clock, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? date = null) =>
        {
            DateOnly day = clock.Today;
            if (!string.IsNullOrWhiteSpace(date) && !DateOnly.TryParseExact(date, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out day))
                return EndpointResults.Invalid("date", "Use the format yyyy-MM-dd.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            // Agents see their own sheet; managers those of agents at their branch; administrators any.
            if (!scope.IsAdmin)
            {
                var agentBranch = await db.Users.Where(u => u.Id == agentId).Select(u => u.BranchId).SingleOrDefaultAsync(ct);
                var allowed = scope.IsDeliveryAgent ? agentId == scope.UserId : scope.IsBranchManager && scope.BranchActive && agentBranch == scope.BranchId;
                if (!allowed) return Results.Forbid();
            }
            var sheet = await queries.RunSheetAsync(agentId, day, ct);
            return sheet is null ? EndpointResults.NotFound("Agent not found.") : TypedResults.Ok(sheet);
        }).WithSummary("Printable run sheet of an agent's delivery attempts on a day.");

        return ops;
    }

    public static RouteGroupBuilder MapManifestEndpoints(this RouteGroupBuilder ops)
    {
        var manifests = ops.MapGroup("/manifests").RequireAuthorization(ApiPolicies.HubOperations);

        manifests.MapGet("", async (DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct, string? direction = null, string? status = null) =>
        {
            if (direction is not (null or "inbound" or "outbound")) return EndpointResults.Invalid("direction", "Use inbound or outbound.");
            ManifestStatus? st = null;
            if (!string.IsNullOrWhiteSpace(status))
            {
                if (!Enum.TryParse<ManifestStatus>(status, true, out var parsed) || !Enum.IsDefined(parsed) || char.IsDigit(status[0])) return EndpointResults.Invalid("status", "Unknown manifest status.");
                st = parsed;
            }
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            return TypedResults.Ok(await queries.ManifestsAsync(scope, direction, st, ct));
        }).WithSummary("Manifests leaving from or arriving at the caller's branch.");

        manifests.MapGet("/destinations", async (AppDbContext db, CancellationToken ct) =>
            TypedResults.Ok(await db.Branches.AsNoTracking().Where(b => b.IsActive).OrderBy(b => b.Code)
                .Select(b => new BranchDirectoryDto(b.Id, b.Code, b.Name, b.Type.ToString(), b.City)).ToListAsync(ct)))
            .WithSummary("Active branches and hubs that can receive a manifest (codes and names only).");

        manifests.MapPost("", async (CreateManifestRequest r, ManifestService service, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (r is null) return EndpointResults.Invalid("body", "A request body is required.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var id = await service.CreateAsync(r, scope, ct);
            var details = await queries.ManifestAsync(id, scope, ct);
            return TypedResults.Created($"/api/v1/manifests/{id}", details!.Manifest);
        }).AddEndpointFilter<IdempotencyFilter>().WithSummary("Open a manifest from a branch to another branch or hub.");

        manifests.MapGet("/{id:guid}", async (Guid id, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!await db.DispatchManifests.AnyAsync(m => m.Id == id, ct)) return EndpointResults.NotFound("Manifest not found.");
            if (!await queries.CanSeeManifestAsync(id, scope, ct)) return Results.Forbid();
            return TypedResults.Ok(await queries.ManifestAsync(id, scope, ct));
        });

        manifests.MapGet("/{id:guid}/candidates", async (Guid id, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var origin = await db.DispatchManifests.Where(m => m.Id == id).Select(m => (Guid?)m.OriginBranchId).SingleOrDefaultAsync(ct);
            if (origin is null) return EndpointResults.NotFound("Manifest not found.");
            if (!scope.CanRunBranch(origin.Value)) return Results.Forbid();
            return TypedResults.Ok(await queries.CandidatesAsync(id, ct));
        }).WithSummary("Shipments at the origin branch that can be loaded.");

        manifests.MapPost("/{id:guid}/items", async (Guid id, ManifestScanRequest r, ManifestService service, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r?.TrackingNumber)) return EndpointResults.Invalid("trackingNumber", "Scan or enter a tracking number.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var shipmentId = await service.LoadAsync(id, r.TrackingNumber, scope, ct);
            return TypedResults.Ok(new ManifestScanResultDto((await queries.ManifestItemAsync(id, shipmentId, ct))!, false));
        }).WithSummary("Scan a shipment onto an open manifest.");

        manifests.MapDelete("/{id:guid}/items/{shipmentId:guid}", async (Guid id, Guid shipmentId, ManifestService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.UnloadAsync(id, shipmentId, scope, ct);
            return Results.NoContent();
        });

        manifests.MapPost("/{id:guid}/dispatch", async (Guid id, ManifestService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.DispatchAsync(id, scope, ct);
            return Results.NoContent();
        }).WithSummary("Dispatch the manifest; every shipment on it gets a dispatch event.");

        manifests.MapPost("/{id:guid}/receive", async (Guid id, ManifestScanRequest r, ManifestService service, DeliveryQueries queries, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(r?.TrackingNumber)) return EndpointResults.Invalid("trackingNumber", "Scan or enter a tracking number.");
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            var (shipmentId, closed) = await service.ReceiveAsync(id, r.TrackingNumber, scope, ct);
            return TypedResults.Ok(new ManifestScanResultDto((await queries.ManifestItemAsync(id, shipmentId, ct))!, closed));
        }).WithSummary("Scan a shipment off a dispatched manifest at the destination.");

        manifests.MapPost("/{id:guid}/close", async (Guid id, CloseManifestRequest r, ManifestService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.CloseAsync(id, r?.AcceptShortages == true, scope, ct);
            return Results.NoContent();
        }).WithSummary("Close a dispatched manifest; unreceived shipments can be recorded as missing (Lost).");

        manifests.MapPost("/{id:guid}/cancel", async (Guid id, ManifestService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            await service.CancelAsync(id, scope, ct);
            return Results.NoContent();
        });

        return ops;
    }

    public static RouteGroupBuilder MapPodFileEndpoints(this RouteGroupBuilder ops)
    {
        // Upload: bearer-token API (no cookies), so there is no ambient credential for a cross-site form to abuse; antiforgery is not used.
        ops.MapPost("/shipments/{id:guid}/pod-files", async (Guid id, [FromForm] string kind, IFormFile file, ShipmentOperations operations, IOptions<DeliveryOptions> options,
            AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (denied, scope) = await ShipmentEndpoints.OperateAsync(id, user, db, ct);
            if (denied is not null) return denied;
            var limit = Math.Max(options.Value.MaxPhotoBytes, options.Value.MaxSignatureBytes);
            if (file is null || file.Length == 0) return EndpointResults.Invalid("file", "Choose an image file.");
            if (file.Length > limit) return EndpointResults.Invalid("file", $"The file is larger than {limit / 1024:N0} KB.");
            byte[] content;
            await using (var stream = file.OpenReadStream())
            {
                using var buffer = new MemoryStream((int)file.Length);
                await stream.CopyToAsync(buffer, ct);
                content = buffer.ToArray();
            }
            var dto = await operations.UploadPodFileAsync(id, kind, content, scope, ct);
            return TypedResults.Created($"/api/v1/shipments/{id}/pod-files/{dto.Id}", dto);
        })
        .RequireAuthorization(ApiPolicies.PodRecord)
        .DisableAntiforgery()
        .WithFormOptions(multipartBodyLengthLimit: 21 * 1024 * 1024)
        .WithSummary("Upload a signature or delivery photo (JPEG/PNG; metadata removed).");

        ops.MapDelete("/shipments/{id:guid}/pod-files/{fileId:guid}", async (Guid id, Guid fileId, ShipmentOperations operations, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (denied, scope) = await ShipmentEndpoints.OperateAsync(id, user, db, ct);
            if (denied is not null) return denied;
            await operations.DeletePodFileAsync(id, fileId, scope, ct);
            return Results.NoContent();
        }).RequireAuthorization(ApiPolicies.PodRecord);

        // Read: anyone who may see the shipment. Served from private storage with no-store caching and no content sniffing.
        ops.MapGet("/shipments/{id:guid}/pod-files/{fileId:guid}", async (Guid id, Guid fileId, IFileStorage storage, AppDbContext db, ClaimsPrincipal user, HttpContext http, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!await scope.Visible(db.Shipments, db).AnyAsync(x => x.Id == id, ct)) return Results.NotFound();
            var file = await db.ProofOfDeliveryFiles.AsNoTracking().Where(f => f.Id == fileId && f.ShipmentId == id)
                .Select(f => new { f.StorageKey, f.ContentType }).SingleOrDefaultAsync(ct);
            if (file is null) return Results.NotFound();
            var stream = await storage.OpenReadAsync(file.StorageKey, ct);
            if (stream is null) return EndpointResults.NotFound("The file is no longer available.");
            http.Response.Headers.CacheControl = "private, no-store";
            http.Response.Headers.XContentTypeOptions = "nosniff";
            http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
            return Results.Stream(stream, file.ContentType);
        });

        return ops;
    }
}
