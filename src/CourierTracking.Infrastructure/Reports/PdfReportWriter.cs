using System.Globalization;
using System.Reflection;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using PdfSharp.Fonts;

namespace CourierTracking.Infrastructure.Reports;

/// <summary>
/// Printable PDF of a report (A4; landscape when the table is wide): title, filters, summary figures, the table with its
/// header repeated on every page, totals, and "page x of y" in the footer. Text uses the embedded Noto Sans font, so the
/// file looks the same on every machine and the server needs no installed fonts.
/// </summary>
public sealed class PdfReportWriter : IReportFileWriter
{
    public string Format => ReportExportFormats.Pdf;
    public string ContentType => "application/pdf";
    /// <summary>A PDF is for reading and printing; past a few thousand rows a spreadsheet is the better tool.</summary>
    public int MaxRows => 5_000;

    private const string FontFamily = "Noto Sans";
    private static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");
    private static readonly Color Navy = new(0x1E, 0x3A, 0x8A);
    private static readonly Color Muted = new(0x64, 0x74, 0x8B);
    private static readonly Color Rule = new(0xCB, 0xD5, 0xE1);
    private static readonly Color Band = new(0xF1, 0xF5, 0xF9);

    static PdfReportWriter() => EmbeddedFontResolver.Register();

    public byte[] Write(ReportResultDto report)
    {
        var document = new Document();
        document.Info.Title = report.Title;
        document.Info.Subject = report.Subtitle;
        DefineStyles(document);

        var landscape = report.Columns.Count > 6;
        var section = document.AddSection();
        section.PageSetup = document.DefaultPageSetup.Clone();
        // A4, with the size given explicitly: the cloned default carries portrait dimensions that Orientation alone does not swap.
        section.PageSetup.Orientation = Orientation.Portrait;
        section.PageSetup.PageWidth = Unit.FromCentimeter(landscape ? 29.7 : 21.0);
        section.PageSetup.PageHeight = Unit.FromCentimeter(landscape ? 21.0 : 29.7);
        section.PageSetup.TopMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.BottomMargin = Unit.FromCentimeter(1.5);
        section.PageSetup.LeftMargin = Unit.FromCentimeter(1.2);
        section.PageSetup.RightMargin = Unit.FromCentimeter(1.2);
        section.PageSetup.FooterDistance = Unit.FromCentimeter(0.6);

        var footer = section.Footers.Primary.AddParagraph();
        footer.Style = "Muted";
        footer.AddText($"{report.Title} · generated {report.GeneratedUtc:yyyy-MM-dd HH:mm} UTC · page ");
        footer.AddPageField();
        footer.AddText(" of ");
        footer.AddNumPagesField();

        section.AddParagraph(report.Title, "Title");
        section.AddParagraph(report.Subtitle, "Muted");
        section.AddParagraph($"Times in {report.ZoneLabel}." + (report.Note is null ? "" : " " + report.Note), "Muted");

        if (report.Summary.Count > 0)
        {
            var stats = section.AddParagraph();
            stats.Format.SpaceBefore = Unit.FromPoint(6);
            stats.Format.SpaceAfter = Unit.FromPoint(4);
            for (var i = 0; i < report.Summary.Count; i++)
            {
                var stat = report.Summary[i];
                if (i > 0) stats.AddText("     ");
                stats.AddFormattedText(stat.Label + ": ", TextFormat.NotBold);
                stats.AddFormattedText(Display(stat.Value, stat.Type), TextFormat.Bold);
            }
        }

        var width = (landscape ? 29.7 : 21.0) - 2.4;
        AddTable(section, report, Unit.FromCentimeter(width));

        if (report.Rows.Count == 0) section.AddParagraph("No rows match these filters.", "Muted");

        var renderer = new PdfDocumentRenderer { Document = document };
        renderer.RenderDocument();
        using var stream = new MemoryStream();
        renderer.PdfDocument.Save(stream, false);
        return stream.ToArray();
    }

    private static void AddTable(Section section, ReportResultDto report, Unit available)
    {
        var table = section.AddTable();
        table.Borders.Bottom.Width = 0;
        table.Format.Font.Size = report.Columns.Count > 10 ? 6.5 : 7.5;
        table.TopPadding = Unit.FromPoint(2);
        table.BottomPadding = Unit.FromPoint(2);
        table.LeftPadding = Unit.FromPoint(3);
        table.RightPadding = Unit.FromPoint(3);

        // Share the width by content length (header and the first rows), within sensible bounds.
        var weights = report.Columns.Select((c, i) =>
            Math.Clamp(Math.Max(ReportFiles.HeaderLabel(c).Length * 0.8, report.Rows.Take(200).Select(r => Display(r[i], c.Type).Length).DefaultIfEmpty(0).Max()), 5, 34)).ToArray();
        var sum = weights.Sum();
        for (var i = 0; i < report.Columns.Count; i++)
        {
            var column = table.AddColumn(Unit.FromPoint(available.Point * weights[i] / sum));
            column.Format.Alignment = ReportColumnTypes.IsNumeric(report.Columns[i].Type) ? ParagraphAlignment.Right : ParagraphAlignment.Left;
        }

        var header = table.AddRow();
        header.HeadingFormat = true;
        header.Shading.Color = Navy;
        header.Format.Font.Color = Colors.White;
        header.Format.Font.Bold = true;
        for (var i = 0; i < report.Columns.Count; i++) header.Cells[i].AddParagraph(ReportFiles.HeaderLabel(report.Columns[i]));

        var band = false;
        foreach (var cells in report.Rows)
        {
            var row = table.AddRow();
            row.Borders.Bottom.Color = Rule;
            row.Borders.Bottom.Width = Unit.FromPoint(0.5);
            if (band) row.Shading.Color = Band;
            band = !band;
            for (var i = 0; i < report.Columns.Count; i++) row.Cells[i].AddParagraph(Display(cells[i], report.Columns[i].Type));
        }

        if (report.Totals is { } totals)
        {
            var row = table.AddRow();
            row.Format.Font.Bold = true;
            row.Borders.Top.Color = Navy;
            row.Borders.Top.Width = Unit.FromPoint(1);
            for (var i = 0; i < report.Columns.Count; i++) row.Cells[i].AddParagraph(Display(totals[i], report.Columns[i].Type));
        }
    }

    /// <summary>Cells as people read them: ₹1,23,456.50 (Indian grouping; Noto Sans has the rupee sign), 95.4%, 31 Dec 2026.</summary>
    public static string Display(string? value, string type)
    {
        if (string.IsNullOrEmpty(value)) return "";
        var inv = CultureInfo.InvariantCulture;
        return type switch
        {
            ReportColumnTypes.Integer when long.TryParse(value, NumberStyles.Integer, inv, out var n) => n.ToString("#,##0", India),
            ReportColumnTypes.Money when decimal.TryParse(value, NumberStyles.Number, inv, out var m) => m.ToString("₹#,##0.00;-₹#,##0.00", India),
            ReportColumnTypes.Decimal when decimal.TryParse(value, NumberStyles.Number, inv, out var d) => d.ToString("#,##0.###", India),
            ReportColumnTypes.Percent when decimal.TryParse(value, NumberStyles.Number, inv, out var p) => p.ToString("0.0", inv) + "%",
            ReportColumnTypes.Date when DateOnly.TryParseExact(value, "yyyy-MM-dd", inv, DateTimeStyles.None, out var date) => date.ToString("dd MMM yyyy", inv),
            ReportColumnTypes.DateTime when DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", inv, DateTimeStyles.None, out var dt) => dt.ToString("dd MMM yyyy HH:mm", inv),
            _ => value,
        };
    }

    private static void DefineStyles(Document document)
    {
        var normal = document.Styles[StyleNames.Normal]!;
        normal.Font.Name = FontFamily;
        normal.Font.Size = 8;
        var title = document.Styles.AddStyle("Title", StyleNames.Normal);
        title.Font.Size = 15;
        title.Font.Bold = true;
        title.Font.Color = Navy;
        title.ParagraphFormat.SpaceAfter = Unit.FromPoint(2);
        var muted = document.Styles.AddStyle("Muted", StyleNames.Normal);
        muted.Font.Size = 7.5;
        muted.Font.Color = Muted;
    }
}

/// <summary>Serves the embedded Noto Sans faces to PDFsharp for every font request.</summary>
internal sealed class EmbeddedFontResolver : IFontResolver
{
    private const string Regular = "CourierTracking.Reports.NotoSans-Regular.ttf";
    private const string Bold = "CourierTracking.Reports.NotoSans-Bold.ttf";
    private static readonly EmbeddedFontResolver Instance = new();
    private static readonly Lock Gate = new();
    private static bool registered;

    /// <summary>PDFsharp allows its global resolver to be set once (or to the same instance again).</summary>
    public static void Register()
    {
        lock (Gate)
        {
            if (registered) return;
            if (GlobalFontSettings.FontResolver is null || ReferenceEquals(GlobalFontSettings.FontResolver, Instance))
                GlobalFontSettings.FontResolver = Instance;
            registered = true;
        }
    }

    public FontResolverInfo? ResolveTypeface(string familyName, bool bold, bool italic) =>
        new(bold ? Bold : Regular, false, italic);

    public byte[]? GetFont(string faceName)
    {
        using var stream = typeof(EmbeddedFontResolver).Assembly.GetManifestResourceStream(faceName);
        if (stream is null) return null;
        using var copy = new MemoryStream();
        stream.CopyTo(copy);
        return copy.ToArray();
    }
}
