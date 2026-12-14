using System.Globalization;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;

namespace CourierTracking.Application.Features.Reports;

/// <summary>Writes report cells in the invariant forms that <see cref="ReportColumnTypes"/> describes.</summary>
public static class ReportCell
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static string Integer(int value) => value.ToString(Inv);
    public static string Integer(long value) => value.ToString(Inv);
    public static string Money(decimal value) => decimal.Round(value, 2, MidpointRounding.AwayFromZero).ToString("0.00", Inv);
    public static string? Money(decimal? value) => value is { } v ? Money(v) : null;
    public static string Decimal(decimal value, int places = 3) => decimal.Round(value, places, MidpointRounding.AwayFromZero).ToString("0.###", Inv);
    public static string? Decimal(double? value, int places = 1) => value is { } v ? Math.Round(v, places, MidpointRounding.AwayFromZero).ToString("0.0##", Inv) : null;
    /// <summary>A share in percent (0–100), one decimal place; null when there is nothing to measure.</summary>
    public static string? Percent(int part, int whole) => whole == 0 ? null : Math.Round(100d * part / whole, 1, MidpointRounding.AwayFromZero).ToString("0.0", Inv);
    public static string? Percent(double? value) => value is { } v ? Math.Round(v, 1, MidpointRounding.AwayFromZero).ToString("0.0", Inv) : null;
    public static string? Date(DateOnly? value) => value?.ToString("yyyy-MM-dd", Inv);
    public static string? LocalDateTime(DateTime? utc, OperationsClock clock) =>
        utc is { } u ? TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(u, DateTimeKind.Utc), clock.Zone).ToString("yyyy-MM-dd HH:mm", Inv) : null;
}

/// <summary>Collects a report's columns, rows, totals and summary figures, then pages them into a <see cref="ReportResultDto"/>.</summary>
public sealed class ReportTable
{
    private readonly List<ReportColumnDto> columns = [];
    private readonly List<ReportStatDto> summary = [];

    public IReadOnlyList<ReportColumnDto> Columns => columns;
    public List<List<string?>> Rows { get; } = [];
    public List<string?>? Totals { get; private set; }
    /// <summary>Set when rows were paged in SQL: the number of rows across all pages.</summary>
    public int? TotalRowCount { get; set; }
    public string? Note { get; set; }

    public ReportTable Column(string key, string label, string type = ReportColumnTypes.Text)
    {
        columns.Add(new ReportColumnDto(key, label, type));
        return this;
    }

    public ReportTable Row(params string?[] cells)
    {
        if (cells.Length != columns.Count) throw new InvalidOperationException($"Row has {cells.Length} cells for {columns.Count} columns.");
        Rows.Add([.. cells]);
        return this;
    }

    public ReportTable Total(params string?[] cells)
    {
        if (cells.Length != columns.Count) throw new InvalidOperationException($"Totals have {cells.Length} cells for {columns.Count} columns.");
        Totals = [.. cells];
        return this;
    }

    public ReportTable Stat(string label, string? value, string type = ReportColumnTypes.Integer)
    {
        summary.Add(new ReportStatDto(label, value, type));
        return this;
    }

    /// <summary>
    /// Builds the result. When <see cref="TotalRowCount"/> is set, <see cref="Rows"/> already holds just the requested page;
    /// otherwise every row is here and the page is cut from them.
    /// </summary>
    public ReportResultDto ToResult(ReportRequest request, OperationsClock clock, string title)
    {
        var total = TotalRowCount ?? Rows.Count;
        var rows = TotalRowCount is null ? Rows.Skip((request.Page - 1) * request.PageSize).Take(request.PageSize).ToList() : Rows;
        return new ReportResultDto(request.Definition.Kind, title, request.Describe(), request.Range?.From, request.Range?.To, request.BranchName,
            clock.UtcNow, clock.ZoneLabel, [.. columns], rows, Totals, [.. summary], request.Page, request.PageSize, total, Note);
    }
}
