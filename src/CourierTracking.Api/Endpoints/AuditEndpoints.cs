using System.Globalization;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure.Auditing;

namespace CourierTracking.Api.Endpoints;

/// <summary>The central audit log: administrators only. Read-only: there is no endpoint that changes or deletes entries.</summary>
public static class AuditEndpoints
{
    public static RouteGroupBuilder MapAuditEndpoints(this RouteGroupBuilder ops)
    {
        var audit = ops.MapGroup("/audit-logs").RequireAuthorization(ApiPolicies.AuditView);

        audit.MapGet("/", async (AuditQueries queries, CancellationToken ct, string? from = null, string? to = null, string? category = null,
            string? action = null, string? entityType = null, string? entityId = null, string? userId = null, string? q = null, int page = 1, int pageSize = 50) =>
        {
            if (!TryFilter(from, to, category, action, entityType, entityId, userId, q, out var filter, out var error)) return error!;
            return Results.Ok(await queries.ListAsync(filter, page, pageSize, ct));
        }).WithSummary("Audit entries, newest first. Dates are business-local days (Operations:TimeZone).");

        audit.MapGet("/filters", (AuditQueries queries, CancellationToken ct) => queries.FiltersAsync(ct))
            .WithSummary("Actions and record types that can be filtered on.");

        audit.MapGet("/export", async (AuditQueries queries, AuditTrail trail, OperationsClock clock, CancellationToken ct, string? from = null, string? to = null,
            string? category = null, string? action = null, string? entityType = null, string? entityId = null, string? userId = null, string? q = null) =>
        {
            if (!TryFilter(from, to, category, action, entityType, entityId, userId, q, out var filter, out var error)) return error!;
            var export = await queries.ExportCsvAsync(filter, ct);
            if (export is null) return EndpointResults.BadRequest($"More than {AuditQueries.MaxExportRows:N0} entries match. Narrow the dates or filters and export again.");
            await trail.SecurityAsync(AuditActions.Exported, null, null, $"Audit log export: {export.Value.Rows} rows", entityType: "AuditLog", ct: ct);
            return Results.File(export.Value.Content, "text/csv; charset=utf-8", $"audit-log-{clock.Today:yyyy-MM-dd}.csv");
        }).WithSummary($"CSV of the filtered entries (oldest first), up to 10,000 rows.");

        return ops;
    }

    private static bool TryFilter(string? from, string? to, string? category, string? action, string? entityType, string? entityId, string? userId, string? q,
        out AuditQueries.Filter filter, out IResult? error)
    {
        filter = null!;
        error = null;
        DateOnly? fromDate = null, toDate = null;
        if (!string.IsNullOrWhiteSpace(from))
        {
            if (!DateOnly.TryParseExact(from, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { error = EndpointResults.Invalid("from", "Use the date format yyyy-MM-dd."); return false; }
            fromDate = d;
        }
        if (!string.IsNullOrWhiteSpace(to))
        {
            if (!DateOnly.TryParseExact(to, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) { error = EndpointResults.Invalid("to", "Use the date format yyyy-MM-dd."); return false; }
            toDate = d;
        }
        if (fromDate > toDate) { error = EndpointResults.Invalid("to", "The end date is before the start date."); return false; }
        if (!string.IsNullOrWhiteSpace(category) && !AuditCategories.All.Contains(category)) { error = EndpointResults.Invalid("category", "Unknown category."); return false; }
        if (q is { Length: > 100 }) { error = EndpointResults.Invalid("q", "Search text is limited to 100 characters."); return false; }
        filter = new AuditQueries.Filter(fromDate, toDate, category, action, entityType, entityId, userId, q);
        return true;
    }
}
