using System.Globalization;
using System.Security.Claims;
using CourierTracking.Api.Authorization;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Auditing;
using CourierTracking.Infrastructure.Queries;
using CourierTracking.Infrastructure.Reports;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Api.Endpoints;

/// <summary>
/// The §13 reports: catalog, one page of a report, and exports (CSV, Excel, PDF) of every matching row.
/// Administrators may choose a branch; branch managers always get their own branch.
/// </summary>
public static class ReportEndpoints
{
    public static RouteGroupBuilder MapReportEndpoints(this RouteGroupBuilder ops)
    {
        var reports = ops.MapGroup("/reports").RequireAuthorization(ApiPolicies.ReportsView).WithTags("Reports");

        reports.MapGet("/", (ClaimsPrincipal user) =>
                TypedResults.Ok(ReportCatalog.AvailableTo(user.IsInRole(StaffRoles.Admin)).Select(d => d.ToDto()).ToList()))
            .WithSummary("The reports the caller may run, with the filters each one takes.");

        reports.MapGet("/{kind}", async (string kind, [AsParameters] ReportQueryParameters query, ReportService service, AppDbContext db,
            OperationsClock clock, ClaimsPrincipal user, CancellationToken ct) =>
        {
            var (request, problem) = await PrepareAsync(kind, query.ToQuery(), db, clock, user, ct);
            if (problem is not null) return problem;
            return Results.Ok(await service.RunAsync(request!, ct));
        }).WithSummary("One page of a report. Dates are business-local days (yyyy-MM-dd); without dates, the last 30 days.");

        reports.MapGet("/{kind}/export", async (string kind, [AsParameters] ReportQueryParameters query, string? format, ReportService service,
            IEnumerable<IReportFileWriter> writers, AppDbContext db, OperationsClock clock, AuditTrail trail, ClaimsPrincipal user, CancellationToken ct) =>
        {
            format = string.IsNullOrWhiteSpace(format) ? ReportExportFormats.Csv : format.Trim().ToLowerInvariant();
            var writer = writers.FirstOrDefault(w => w.Format == format);
            if (writer is null) return EndpointResults.Invalid("format", $"Use one of: {string.Join(", ", ReportExportFormats.All)}.");
            var (request, problem) = await PrepareAsync(kind, query.ToQuery(), db, clock, user, ct);
            if (problem is not null) return problem;

            // One extra row tells whether the report is over the format's limit without reading everything.
            var report = await service.RunAsync(request! with { Page = 1, PageSize = writer.MaxRows + 1 }, ct);
            if (report.TotalRows > writer.MaxRows)
                return EndpointResults.BadRequest($"This report has {report.TotalRows.ToString("N0", CultureInfo.InvariantCulture)} rows; " +
                    $"{format.ToUpperInvariant()} exports are limited to {writer.MaxRows.ToString("N0", CultureInfo.InvariantCulture)}. Narrow the filters or choose another format.");

            var content = writer.Write(report);
            // Reports can contain customer and financial data: record who exported what (never the data itself).
            await trail.SecurityAsync(AuditActions.Exported, null, null,
                $"Report export: {report.Title}, {report.Rows.Count:N0} rows, {format.ToUpperInvariant()} ({report.Subtitle})", entityType: "Report", entityId: request!.Definition.Kind, ct: ct);
            return Results.File(content, writer.ContentType, ReportFiles.FileName(report, format, clock.Today));
        }).WithSummary("Every matching row as csv, xlsx or pdf (format=…). CSV and Excel up to 50,000 rows, PDF up to 5,000.");

        return ops;
    }

    private static async Task<(ReportRequest? Request, IResult? Problem)> PrepareAsync(string kind, ReportQuery query, AppDbContext db, OperationsClock clock,
        ClaimsPrincipal user, CancellationToken ct)
    {
        var definition = ReportCatalog.Find(kind);
        if (definition is null) return (null, EndpointResults.NotFound("There is no such report."));
        var scope = await OperatorScope.ResolveAsync(user, db, ct);
        if (definition.AdminOnly && !scope.IsAdmin) return (null, EndpointResults.Forbidden("Only administrators can run this report."));
        if (!scope.IsAdmin && scope.ManagedBranchId is null) return (null, EndpointResults.Forbidden("Reports need an active branch on your account."));
        if (!ReportRequest.TryParse(definition, query, clock, out var request, out var errors))
            return (null, TypedResults.ValidationProblem(errors, title: "Please correct the highlighted fields."));

        // Branch managers always see their own branch, whatever was asked for.
        var branchId = scope.IsAdmin ? request.BranchId : scope.ManagedBranchId;
        string? branchName = null;
        if (branchId is { } id)
        {
            branchName = await db.Branches.AsNoTracking().Where(b => b.Id == id).Select(b => b.Name).SingleOrDefaultAsync(ct);
            if (branchName is null) return (null, EndpointResults.NotFound("Branch not found."));
        }
        return (request.WithBranch(branchId, branchName), null);
    }

    /// <summary>Query-string binding for <see cref="ReportQuery"/>.</summary>
    public sealed class ReportQueryParameters
    {
        [FromQuery] public string? From { get; set; }
        [FromQuery] public string? To { get; set; }
        [FromQuery] public Guid? BranchId { get; set; }
        [FromQuery] public string? Status { get; set; }
        [FromQuery] public string? ServiceType { get; set; }
        [FromQuery] public string? PaymentMode { get; set; }
        [FromQuery] public string? Search { get; set; }
        [FromQuery] public string? GroupBy { get; set; }
        [FromQuery] public string? Role { get; set; }
        [FromQuery] public string? CodStatus { get; set; }
        [FromQuery] public string? ReturnReason { get; set; }
        [FromQuery] public bool? IncludeVoid { get; set; }
        [FromQuery] public int? Page { get; set; }
        [FromQuery] public int? PageSize { get; set; }

        public ReportQuery ToQuery() => new()
        {
            From = From, To = To, BranchId = BranchId, Status = Status, ServiceType = ServiceType, PaymentMode = PaymentMode, Search = Search,
            GroupBy = GroupBy, Role = Role, CodStatus = CodStatus, ReturnReason = ReturnReason, IncludeVoid = IncludeVoid, Page = Page, PageSize = PageSize,
        };
    }
}
