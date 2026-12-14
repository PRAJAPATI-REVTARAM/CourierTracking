using System.Globalization;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace CourierTracking.Infrastructure.Reports;

/// <summary>
/// Excel workbook (.xlsx, Open XML) with one sheet: title, filters, header row, data rows and totals.
/// Numbers and dates are real spreadsheet values with number formats, so they can be summed and sorted. Text is written
/// as inline strings, never as formulas, so exported names cannot run formulas. The header row is frozen and filterable.
/// </summary>
public sealed class XlsxReportWriter : IReportFileWriter
{
    public string Format => ReportExportFormats.Excel;
    public string ContentType => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet";
    public int MaxRows => 50_000;

    // Cell style indexes in the stylesheet built below.
    private const uint StyleText = 0, StyleTitle = 1, StyleMuted = 2, StyleHeader = 3, StyleInteger = 4, StyleDecimal = 5, StyleMoney = 6,
        StylePercent = 7, StyleDate = 8, StyleDateTime = 9, StyleTotalText = 10, StyleTotalInteger = 11, StyleTotalDecimal = 12,
        StyleTotalMoney = 13, StyleTotalPercent = 14;

    private const int HeaderRow = 4;

    public byte[] Write(ReportResultDto report)
    {
        using var stream = new MemoryStream();
        using (var document = SpreadsheetDocument.Create(stream, SpreadsheetDocumentType.Workbook))
        {
            var workbookPart = document.AddWorkbookPart();
            workbookPart.Workbook = new Workbook();
            var styles = workbookPart.AddNewPart<WorkbookStylesPart>();
            styles.Stylesheet = BuildStylesheet();

            var sheetPart = workbookPart.AddNewPart<WorksheetPart>();
            var data = new SheetData();
            var columnCount = report.Columns.Count;

            data.Append(TextRow(1, report.Title, StyleTitle));
            data.Append(TextRow(2, report.Subtitle, StyleMuted));
            data.Append(TextRow(3, $"Generated {report.GeneratedUtc:yyyy-MM-dd HH:mm} UTC · times in {report.ZoneLabel}" + (report.Note is null ? "" : " · " + report.Note), StyleMuted));

            var header = new Row { RowIndex = HeaderRow };
            for (var i = 0; i < columnCount; i++) header.Append(Text(Ref(i, HeaderRow), ReportFiles.HeaderLabel(report.Columns[i]), StyleHeader));
            data.Append(header);

            uint rowIndex = HeaderRow;
            foreach (var row in report.Rows) data.Append(DataRow(++rowIndex, report.Columns, row, total: false));
            if (report.Totals is { } totals) data.Append(DataRow(++rowIndex, report.Columns, totals, total: true));

            var worksheet = new Worksheet();
            // Freeze everything above the first data row.
            worksheet.Append(new SheetViews(new SheetView(new Pane
            {
                VerticalSplit = HeaderRow, TopLeftCell = Ref(0, HeaderRow + 1), ActivePane = PaneValues.BottomLeft, State = PaneStateValues.Frozen,
            }) { WorkbookViewId = 0 }));
            worksheet.Append(BuildColumns(report));
            worksheet.Append(data);
            if (columnCount > 0)
                worksheet.Append(new AutoFilter { Reference = $"{Ref(0, HeaderRow)}:{Ref(columnCount - 1, Math.Max(HeaderRow, rowIndex - (report.Totals is null ? 0u : 1u)))}" });
            sheetPart.Worksheet = worksheet;

            var sheets = workbookPart.Workbook.AppendChild(new Sheets());
            sheets.Append(new Sheet { Id = workbookPart.GetIdOfPart(sheetPart), SheetId = 1, Name = SheetName(report.Title) });
            if (columnCount > 0)
                workbookPart.Workbook.Append(new DefinedNames(new DefinedName($"'{SheetName(report.Title)}'!$A${HeaderRow}:${ColumnName(columnCount - 1)}${Math.Max(HeaderRow, rowIndex)}")
                    { Name = "_xlnm._FilterDatabase", LocalSheetId = 0, Hidden = true }));
            workbookPart.Workbook.Save();
        }
        return stream.ToArray();
    }

    private static Row TextRow(uint index, string text, uint style)
    {
        var row = new Row { RowIndex = index };
        row.Append(Text(Ref(0, index), text, style));
        return row;
    }

    private static Row DataRow(uint index, List<ReportColumnDto> columns, List<string?> cells, bool total)
    {
        var row = new Row { RowIndex = index };
        for (var i = 0; i < columns.Count; i++)
        {
            var value = cells[i];
            var reference = Ref(i, index);
            if (string.IsNullOrEmpty(value))
            {
                if (total) row.Append(new Cell { CellReference = reference, StyleIndex = StyleTotalText });
                continue;
            }
            row.Append(columns[i].Type switch
            {
                ReportColumnTypes.Integer => Number(reference, value, total ? StyleTotalInteger : StyleInteger),
                ReportColumnTypes.Decimal => Number(reference, value, total ? StyleTotalDecimal : StyleDecimal),
                ReportColumnTypes.Money => Number(reference, value, total ? StyleTotalMoney : StyleMoney),
                ReportColumnTypes.Percent => Number(reference, value, total ? StyleTotalPercent : StylePercent),
                ReportColumnTypes.Date when DateOnly.TryParseExact(value, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)
                    => Serial(reference, d.ToDateTime(TimeOnly.MinValue).ToOADate(), StyleDate),
                ReportColumnTypes.DateTime when DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture, DateTimeStyles.None, out var dt)
                    => Serial(reference, dt.ToOADate(), StyleDateTime),
                _ => Text(reference, value, total ? StyleTotalText : StyleText),
            });
        }
        return row;
    }

    private static Cell Text(string reference, string value, uint style) =>
        new(new InlineString(new Text(Clean(value)) { Space = SpaceProcessingModeValues.Preserve })) { CellReference = reference, DataType = CellValues.InlineString, StyleIndex = style };

    private static Cell Number(string reference, string value, uint style) =>
        decimal.TryParse(value, NumberStyles.Number, CultureInfo.InvariantCulture, out var n)
            ? new Cell(new CellValue(n)) { CellReference = reference, DataType = CellValues.Number, StyleIndex = style }
            : Text(reference, value, StyleText);

    private static Cell Serial(string reference, double serial, uint style) =>
        new(new CellValue(serial.ToString("0.########", CultureInfo.InvariantCulture))) { CellReference = reference, StyleIndex = style };

    /// <summary>XML 1.0 cannot carry most control characters; drop them rather than produce a file Excel refuses to open.</summary>
    private static string Clean(string value) =>
        value.Any(c => char.IsControl(c) && c is not ('\t' or '\n' or '\r')) ? new string([.. value.Where(c => !char.IsControl(c) || c is '\t' or '\n' or '\r')]) : value;

    private static Columns BuildColumns(ReportResultDto report)
    {
        var columns = new Columns();
        for (var i = 0; i < report.Columns.Count; i++)
        {
            var column = report.Columns[i];
            var longest = report.Rows.Take(500).Select(r => r[i]?.Length ?? 0).DefaultIfEmpty(0).Max();
            var width = Math.Clamp(Math.Max(ReportFiles.HeaderLabel(column).Length, longest) + 3, 9, 48);
            if (column.Type is ReportColumnTypes.Money) width = Math.Max(width, 14);
            if (column.Type is ReportColumnTypes.DateTime) width = Math.Max(width, 17);
            columns.Append(new Column { Min = (uint)i + 1, Max = (uint)i + 1, Width = width, CustomWidth = true });
        }
        return columns;
    }

    private static Stylesheet BuildStylesheet()
    {
        var fonts = new Fonts(
            new Font(new FontSize { Val = 10 }, new FontName { Val = "Calibri" }),
            new Font(new Bold(), new FontSize { Val = 14 }, new FontName { Val = "Calibri" }),
            new Font(new FontSize { Val = 9 }, new Color { Rgb = "FF64748B" }, new FontName { Val = "Calibri" }),
            new Font(new Bold(), new FontSize { Val = 10 }, new Color { Rgb = "FFFFFFFF" }, new FontName { Val = "Calibri" }),
            new Font(new Bold(), new FontSize { Val = 10 }, new FontName { Val = "Calibri" }));
        var fills = new Fills(
            new Fill(new PatternFill { PatternType = PatternValues.None }),
            new Fill(new PatternFill { PatternType = PatternValues.Gray125 }),
            new Fill(new PatternFill(new ForegroundColor { Rgb = "FF1E3A8A" }) { PatternType = PatternValues.Solid }),
            new Fill(new PatternFill(new ForegroundColor { Rgb = "FFE2E8F0" }) { PatternType = PatternValues.Solid }));
        var borders = new Borders(
            new Border(),
            new Border(new LeftBorder(), new RightBorder(), new TopBorder(new Color { Rgb = "FF94A3B8" }) { Style = BorderStyleValues.Thin }, new BottomBorder(), new DiagonalBorder()));
        var formats = new NumberingFormats(
            new NumberingFormat { NumberFormatId = 164, FormatCode = "#,##0.00" },
            new NumberingFormat { NumberFormatId = 165, FormatCode = "0.0\"%\"" },
            new NumberingFormat { NumberFormatId = 166, FormatCode = "yyyy-mm-dd" },
            new NumberingFormat { NumberFormatId = 167, FormatCode = "yyyy-mm-dd hh:mm" },
            new NumberingFormat { NumberFormatId = 168, FormatCode = "#,##0.###" });

        CellFormat Format(uint font, uint numberFormat = 0, uint fill = 0, uint border = 0) => new()
        {
            FontId = font, FillId = fill, BorderId = border, NumberFormatId = numberFormat,
            ApplyFont = font != 0, ApplyFill = fill != 0, ApplyBorder = border != 0, ApplyNumberFormat = numberFormat != 0,
        };

        var cellFormats = new CellFormats(
            Format(0),                 // StyleText
            Format(1),                 // StyleTitle
            Format(2),                 // StyleMuted
            Format(3, 0, 2),           // StyleHeader
            Format(0, 3),              // StyleInteger (#,##0)
            Format(0, 168),            // StyleDecimal
            Format(0, 164),            // StyleMoney
            Format(0, 165),            // StylePercent
            Format(0, 166),            // StyleDate
            Format(0, 167),            // StyleDateTime
            Format(4, 0, 3, 1),        // StyleTotalText
            Format(4, 3, 3, 1),        // StyleTotalInteger
            Format(4, 168, 3, 1),      // StyleTotalDecimal
            Format(4, 164, 3, 1),      // StyleTotalMoney
            Format(4, 165, 3, 1));     // StyleTotalPercent
        return new Stylesheet(formats, fonts, fills, borders, new CellStyleFormats(new CellFormat()), cellFormats,
            new CellStyles(new CellStyle { Name = "Normal", FormatId = 0, BuiltinId = 0 }));
    }

    private static string SheetName(string title)
    {
        var invalid = new[] { '\\', '/', '?', '*', '[', ']', ':', '\'' };
        var name = new string([.. title.Where(c => !invalid.Contains(c))]);
        return name.Length > 31 ? name[..31] : name;
    }

    private static string Ref(int column, uint row) => ColumnName(column) + row.ToString(CultureInfo.InvariantCulture);

    private static string ColumnName(int index)
    {
        var name = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) name = (char)('A' + (n - 1) % 26) + name;
        return name;
    }
}
