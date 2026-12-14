using System.Globalization;
using CourierTracking.Application.Common;
using CourierTracking.Contracts.Api;

namespace CourierTracking.Application.Features.Reports;

/// <summary>Turns a report (every row, not one page) into a downloadable file.</summary>
public interface IReportFileWriter
{
    string Format { get; }
    string ContentType { get; }
    /// <summary>The most rows this format writes; larger reports must be narrowed first.</summary>
    int MaxRows { get; }
    byte[] Write(ReportResultDto report);
}

public static class ReportFiles
{
    /// <summary>e.g. "daily-bookings-2026-12-01-to-2026-12-31.xlsx".</summary>
    public static string FileName(ReportResultDto report, string extension, DateOnly today)
    {
        var dates = report.From is { } f && report.To is { } t
            ? $"{f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}-to-{t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}"
            : today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        return $"{report.Kind}-{dates}.{extension}";
    }

    /// <summary>Column labels with the unit for money columns, as used in file headers.</summary>
    public static string HeaderLabel(ReportColumnDto column) => column.Type switch
    {
        ReportColumnTypes.Percent => column.Label + " (%)",
        _ => column.Label,
    };
}

/// <summary>
/// CSV (RFC 4180, UTF-8 with BOM): a header row, the data rows and, when the report has totals, a final totals row.
/// Numbers are written plainly (1234.50) so spreadsheets read them as numbers. Text that looks like a formula is neutralised.
/// </summary>
public sealed class CsvReportWriter : IReportFileWriter
{
    public string Format => ReportExportFormats.Csv;
    public string ContentType => "text/csv; charset=utf-8";
    public int MaxRows => 50_000;

    public byte[] Write(ReportResultDto report)
    {
        var csv = new CsvBuilder();
        foreach (var column in report.Columns) csv.Text(ReportFiles.HeaderLabel(column));
        csv.EndRow();
        foreach (var row in report.Rows) WriteRow(csv, report.Columns, row);
        if (report.Totals is { } totals) WriteRow(csv, report.Columns, totals);
        return csv.ToUtf8WithBom();
    }

    private static void WriteRow(CsvBuilder csv, List<ReportColumnDto> columns, List<string?> row)
    {
        for (var i = 0; i < columns.Count; i++)
        {
            var value = row[i];
            // Numeric and date cells were produced by the report itself in invariant form; only text can carry user input.
            if (ReportColumnTypes.IsNumeric(columns[i].Type) && decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var number))
                csv.Number(number);
            else
                csv.Text(value);
        }
        csv.EndRow();
    }
}
