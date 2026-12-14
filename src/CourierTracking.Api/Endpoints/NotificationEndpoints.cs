using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Notifications;
using CourierTracking.Infrastructure.Queries;

namespace CourierTracking.Api.Endpoints;

/// <summary>Phase 7 notification administration: templates, the outbox (including the failed queue), opt-outs and provider status.</summary>
public static class NotificationEndpoints
{
    public static RouteGroupBuilder MapNotificationEndpoints(this RouteGroupBuilder ops)
    {
        var admin = ops.MapGroup("/notifications").RequireAuthorization(ApiPolicies.NotificationsManage);

        admin.MapGet("/templates", (NotificationAdminService service, CancellationToken ct) => service.TemplatesAsync(ct))
            .WithSummary("All templates, the allowed placeholders and which providers are configured (no credentials).");
        admin.MapPut("/templates/{id:guid}", async (Guid id, SaveNotificationTemplateRequest r, NotificationAdminService service, ClaimsPrincipal user, CancellationToken ct) =>
        {
            await service.SaveTemplateAsync(id, r, BillingEndpoints.UserId(user), ct);
            return TypedResults.NoContent();
        });
        admin.MapPost("/templates/preview", (PreviewTemplateRequest r, NotificationAdminService service) => service.Preview(r))
            .WithSummary("Render a draft with sample values.");

        admin.MapGet("/messages", (NotificationAdminService service, CancellationToken ct, string? status = null, string? channel = null, string? q = null,
            Guid? shipmentId = null, int page = 1, int pageSize = 25) => service.MessagesAsync(status, channel, q, shipmentId, page, pageSize, ct))
            .WithSummary("The outbox: pending, sent, failed (the failed queue), skipped and cancelled messages.");
        admin.MapGet("/messages/{id:guid}/attempts", (Guid id, NotificationAdminService service, CancellationToken ct) => service.AttemptsAsync(id, ct));
        admin.MapPost("/messages/{id:guid}/retry", async (Guid id, NotificationAdminService service, CancellationToken ct) =>
        {
            await service.RetryAsync(id, ct);
            return TypedResults.NoContent();
        });
        admin.MapPost("/messages/retry-failed", async (NotificationAdminService service, CancellationToken ct) => TypedResults.Ok(new BulkResultDto(await service.RetryFailedAsync(ct))));
        admin.MapPost("/messages/{id:guid}/cancel", async (Guid id, NotificationAdminService service, CancellationToken ct) =>
        {
            await service.CancelAsync(id, ct);
            return TypedResults.NoContent();
        });

        admin.MapGet("/opt-outs", (NotificationAdminService service, CancellationToken ct, string? q = null) => service.OptOutsAsync(q, ct));
        admin.MapPost("/opt-outs", async (CreateOptOutRequest r, NotificationAdminService service, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var id = await service.AddOptOutAsync(r, BillingEndpoints.UserId(user), ct);
            return TypedResults.Created($"/api/v1/notifications/opt-outs/{id}", new { id });
        }).WithSummary("Stop messages to an email address or mobile number. Waiting messages to it are cancelled.");
        admin.MapDelete("/opt-outs/{id:guid}", async (Guid id, NotificationAdminService service, CancellationToken ct) =>
        {
            await service.RemoveOptOutAsync(id, ct);
            return TypedResults.NoContent();
        });

        // Shipment page: the messages sent about one shipment, for staff who can see the shipment (recipients masked for non-admins).
        ops.MapGet("/shipments/{id:guid}/notifications", async (Guid id, NotificationAdminService service, AppDbContext db, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var scope = await OperatorScope.ResolveAsync(user, db, ct);
            if (!await ShipmentVisibleAsync(id, scope, db, ct)) return EndpointResults.NotFound("Shipment not found.");
            var result = await service.MessagesAsync(null, null, null, id, 1, 50, ct);
            var items = result.Page.Items.Select(m => m with { Body = scope.IsAdmin ? m.Body : null, Subject = scope.IsAdmin ? m.Subject : null,
                Recipient = scope.IsAdmin ? m.Recipient : Mask(m.Recipient), CanRetry = scope.IsAdmin && m.CanRetry, CanCancel = scope.IsAdmin && m.CanCancel }).ToList();
            return TypedResults.Ok(items);
        }).RequireAuthorization(ApiPolicies.HubOperations).WithSummary("Customer messages for one shipment.");

        return ops;
    }

    private static async Task<bool> ShipmentVisibleAsync(Guid id, OperatorScope scope, AppDbContext db, CancellationToken ct) =>
        await Microsoft.EntityFrameworkCore.EntityFrameworkQueryableExtensions.AnyAsync(scope.Visible(db.Shipments, db), s => s.Id == id, ct);

    /// <summary>"+919810012345" becomes "+91••••••2345"; "asha@example.com" becomes "a•••@example.com".</summary>
    internal static string Mask(string recipient)
    {
        var at = recipient.IndexOf('@');
        if (at > 0) return recipient[0] + new string('•', Math.Min(3, at)) + recipient[at..];
        return recipient.Length <= 7 ? new string('•', recipient.Length) : recipient[..3] + new string('•', recipient.Length - 7) + recipient[^4..];
    }
}
