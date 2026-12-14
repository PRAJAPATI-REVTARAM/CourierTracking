using System.Text.Json;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Auditing;

/// <summary>Read side of the audit log: filtered, paged list and CSV export (§13 Audit activity report).</summary>
public sealed class AuditQueries(AppDbContext db, OperationsClock clock)
{
    public const int MaxPageSize = 100;
    public const int MaxExportRows = 10_000;

    public sealed record Filter(DateOnly? From, DateOnly? To, string? Category, string? Action, string? EntityType, string? EntityId, string? UserId, string? Q);

    public async Task<PagedResult<AuditLogDto>> ListAsync(Filter filter, int page, int pageSize, CancellationToken ct)
    {
        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, MaxPageSize);
        var query = Apply(filter);
        var total = await query.CountAsync(ct);
        var rows = await query.OrderByDescending(a => a.OccurredUtc).ThenByDescending(a => a.Id)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        var branches = await BranchCodesAsync(ct);
        return new PagedResult<AuditLogDto>(total, page, pageSize, rows.Select(r => ToDto(r, branches)).ToList());
    }

    /// <summary>Null when more than <see cref="MaxExportRows"/> entries match.</summary>
    public async Task<(byte[] Content, int Rows)?> ExportCsvAsync(Filter filter, CancellationToken ct)
    {
        var rows = await Apply(filter).OrderBy(a => a.OccurredUtc).ThenBy(a => a.Id).Take(MaxExportRows + 1).ToListAsync(ct);
        if (rows.Count > MaxExportRows) return null;
        var branches = await BranchCodesAsync(ct);
        var csv = new CsvBuilder().Row($"Time (UTC)", "Category", "Action", "User", "Record type", "Record", "Record id", "Summary", "Changes", "IP address", "Correlation id");
        foreach (var dto in rows.Select(r => ToDto(r, branches)))
        {
            csv.DateTime(dto.OccurredUtc).Text(dto.Category).Text(dto.Action).Text(dto.UserName).Text(dto.EntityType).Text(dto.EntityLabel)
                .Text(dto.EntityId).Text(dto.Summary)
                .Text(string.Join("; ", dto.Changes.Select(c => c.Old is null ? $"{c.Property}: {c.New}" : $"{c.Property}: {c.Old} → {c.New}")))
                .Text(dto.IpAddress).Text(dto.CorrelationId).EndRow();
        }
        return (csv.ToUtf8WithBom(), rows.Count);
    }

    public async Task<AuditFiltersDto> FiltersAsync(CancellationToken ct)
    {
        var types = await db.AuditLogs.AsNoTracking().Where(a => a.EntityType != null).Select(a => a.EntityType!).Distinct().OrderBy(t => t).ToListAsync(ct);
        return new AuditFiltersDto([.. AuditActions.Data, .. AuditActions.Security], types);
    }

    private IQueryable<AuditLog> Apply(Filter f)
    {
        var query = db.AuditLogs.AsNoTracking();
        if (f.From is { } from) { var start = clock.StartOfDayUtc(from); query = query.Where(a => a.OccurredUtc >= start); }
        if (f.To is { } to) { var end = clock.StartOfDayUtc(to.AddDays(1)); query = query.Where(a => a.OccurredUtc < end); }
        if (!string.IsNullOrWhiteSpace(f.Category)) query = query.Where(a => a.Category == f.Category);
        if (!string.IsNullOrWhiteSpace(f.Action)) query = query.Where(a => a.Action == f.Action);
        if (!string.IsNullOrWhiteSpace(f.EntityType)) query = query.Where(a => a.EntityType == f.EntityType);
        if (!string.IsNullOrWhiteSpace(f.EntityId)) query = query.Where(a => a.EntityId == f.EntityId);
        if (!string.IsNullOrWhiteSpace(f.UserId)) query = query.Where(a => a.UserId == f.UserId);
        if (!string.IsNullOrWhiteSpace(f.Q))
        {
            var q = f.Q.Trim();
            query = query.Where(a => (a.UserName != null && a.UserName.Contains(q)) || (a.EntityLabel != null && a.EntityLabel.Contains(q))
                || a.EntityId == q || (a.Summary != null && a.Summary.Contains(q)) || a.IpAddress == q || a.CorrelationId == q);
        }
        return query;
    }

    private Task<Dictionary<string, string>> BranchCodesAsync(CancellationToken ct) =>
        db.Branches.AsNoTracking().ToDictionaryAsync(b => b.Id.ToString(), b => b.Code, StringComparer.OrdinalIgnoreCase, ct);

    private static AuditLogDto ToDto(AuditLog r, IReadOnlyDictionary<string, string> branches)
    {
        var changes = r.Changes is null ? [] : JsonSerializer.Deserialize<List<AuditChangeDto>>(r.Changes) ?? [];
        // Branch ids are shown as branch codes so the entry reads without a lookup.
        changes = changes.Select(c => c.Property.EndsWith("BranchId", StringComparison.Ordinal)
            ? c with { Old = BranchName(c.Old, branches), New = BranchName(c.New, branches) } : c).ToList();
        return new AuditLogDto(r.Id, r.OccurredUtc, r.Category, r.Action, r.UserId, r.UserName, r.EntityType, r.EntityId, r.EntityLabel,
            r.Summary, r.IpAddress, r.CorrelationId, changes);
    }

    private static string? BranchName(string? id, IReadOnlyDictionary<string, string> branches) =>
        id is not null && branches.TryGetValue(id, out var code) ? code : id;
}
