using System.IO.Compression;
using System.Text;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Reports;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure.Reports;
using CourierTracking.Web.Services;
using Microsoft.Extensions.Options;

namespace CourierTracking.UnitTests.Reports;

public sealed class ReportCatalogTests
{
    [Fact]
    public void Every_report_kind_has_one_definition_with_a_title_and_filters()
    {
        Assert.Equal(ReportKinds.All.OrderBy(k => k), ReportCatalog.All.Select(d => d.Kind).OrderBy(k => k));
        Assert.All(ReportCatalog.All, d =>
        {
            Assert.False(string.IsNullOrWhiteSpace(d.Title));
            Assert.NotEmpty(d.Filters);
            Assert.Equal(d.Has(ReportFilters.Period), d.DateBasis is not null);
            Assert.Equal(d.Has(ReportFilters.GroupBy), d.GroupByOptions.Count > 0);
            Assert.Equal(d.Has(ReportFilters.Status), d.StatusOptions.Count > 0);
        });
    }

    [Fact]
    public void Only_the_audit_report_is_for_administrators_only()
    {
        Assert.Equal([ReportKinds.AuditActivity], ReportCatalog.All.Where(d => d.AdminOnly).Select(d => d.Kind));
        Assert.DoesNotContain(ReportCatalog.AvailableTo(isAdmin: false), d => d.AdminOnly);
    }

    [Theory]
    [InlineData("daily-bookings", ReportKinds.DailyBookings)]
    [InlineData("DAILY-BOOKINGS", ReportKinds.DailyBookings)]
    [InlineData("shipments", ReportKinds.ShipmentStatus)]
    public void Reports_are_found_by_kind_ignoring_case(string kind, string expected) => Assert.Equal(expected, ReportCatalog.Find(kind)!.Kind);

    [Fact]
    public void Unknown_kinds_are_not_found() => Assert.Null(ReportCatalog.Find("payroll"));
}

public sealed class ReportRequestTests
{
    // 12 Dec 2026, 20:00 UTC = 13 Dec 2026, 01:30 in India: "today" is the 13th there.
    private static readonly OperationsClock Clock = new(new FixedTime(new DateTimeOffset(2026, 12, 12, 20, 0, 0, TimeSpan.Zero)),
        Options.Create(new OperationsOptions { TimeZone = "Asia/Kolkata", TimeZoneLabel = "IST" }));

    private static ReportDefinition Report(string kind) => ReportCatalog.Find(kind)!;

    private static ReportRequest Parse(string kind, ReportQuery query)
    {
        Assert.True(ReportRequest.TryParse(Report(kind), query, Clock, out var request, out var errors), string.Join("; ", errors.Select(e => e.Key + ": " + string.Join(",", e.Value))));
        return request;
    }

    private static Dictionary<string, string[]> Errors(string kind, ReportQuery query)
    {
        Assert.False(ReportRequest.TryParse(Report(kind), query, Clock, out _, out var errors));
        return errors;
    }

    [Fact]
    public void Without_dates_a_report_covers_the_last_30_business_days()
    {
        var r = Parse(ReportKinds.DailyBookings, new ReportQuery());
        Assert.Equal(new DateOnly(2026, 12, 13), r.Range!.To);
        Assert.Equal(new DateOnly(2026, 11, 14), r.Range.From);
        Assert.Equal(new DateTime(2026, 11, 13, 18, 30, 0, DateTimeKind.Utc), r.StartUtc);
        Assert.Equal(1, r.Page);
        Assert.Equal(ReportRequest.DefaultPageSize, r.PageSize);
    }

    [Fact]
    public void A_start_date_alone_runs_to_today_and_an_end_date_alone_is_that_day()
    {
        var fromOnly = Parse(ReportKinds.Revenue, new ReportQuery { From = "2026-12-01" });
        Assert.Equal((new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 13)), (fromOnly.Range!.From, fromOnly.Range.To));
        var toOnly = Parse(ReportKinds.Revenue, new ReportQuery { To = "2026-12-05" });
        Assert.Equal((new DateOnly(2026, 12, 5), new DateOnly(2026, 12, 5)), (toOnly.Range!.From, toOnly.Range.To));
    }

    [Fact]
    public void Snapshot_reports_have_no_period_and_ignore_dates()
    {
        var r = Parse(ReportKinds.PendingDeliveries, new ReportQuery { From = "not a date" });
        Assert.Null(r.Range);
        Assert.Equal("Current position · All branches", r.Describe());
    }

    [Fact]
    public void Filters_a_report_does_not_offer_are_ignored()
    {
        var r = Parse(ReportKinds.BranchPerformance, new ReportQuery { Status = "Nonsense", ServiceType = "Nonsense", Search = "x" });
        Assert.Null(r.Status);
        Assert.Null(r.ServiceType);
        Assert.Null(r.Search);
    }

    [Theory]
    [InlineData("2026-02-30", null, "from")]
    [InlineData(null, "13/12/2026", "to")]
    [InlineData("2026-12-10", "2026-12-01", "period")]
    [InlineData("2026-12-01", "2026-12-20", "period")]   // in the future
    [InlineData("2024-12-01", "2026-12-01", "period")]   // longer than 366 days
    public void Bad_periods_are_rejected(string? from, string? to, string field) =>
        Assert.Contains(field, Errors(ReportKinds.DailyBookings, new ReportQuery { From = from, To = to }).Keys);

    [Fact]
    public void Enum_filters_accept_names_only_and_statuses_must_belong_to_the_report()
    {
        Assert.Contains("serviceType", Errors(ReportKinds.DailyBookings, new ReportQuery { ServiceType = "2" }).Keys);
        Assert.Contains("status", Errors(ReportKinds.PendingDeliveries, new ReportQuery { Status = "Delivered" }).Keys);
        var ok = Parse(ReportKinds.PendingDeliveries, new ReportQuery { Status = "outfordelivery", ServiceType = "express", PaymentMode = "CashOnDelivery" });
        Assert.Equal(Domain.ShipmentStatus.OutForDelivery, ok.Status);
        Assert.Equal(Domain.ServiceType.Express, ok.ServiceType);
        Assert.Equal(Domain.PaymentMode.CashOnDelivery, ok.PaymentMode);
    }

    [Fact]
    public void Group_by_defaults_to_the_first_option_and_rejects_others()
    {
        Assert.Equal(ReportCatalog.GroupByDay, Parse(ReportKinds.Revenue, new ReportQuery()).GroupBy);
        Assert.Equal(ReportCatalog.GroupByMonth, Parse(ReportKinds.Revenue, new ReportQuery { GroupBy = "MONTH" }).GroupBy);
        Assert.Contains("groupBy", Errors(ReportKinds.Revenue, new ReportQuery { GroupBy = "service" }).Keys);
    }

    [Theory]
    [InlineData(0, 50, "page")]
    [InlineData(1, 0, "pageSize")]
    [InlineData(1, 201, "pageSize")]
    public void Paging_is_bounded(int page, int pageSize, string field) =>
        Assert.Contains(field, Errors(ReportKinds.Tax, new ReportQuery { Page = page, PageSize = pageSize }).Keys);

    [Fact]
    public void Long_searches_are_rejected() =>
        Assert.Contains("search", Errors(ReportKinds.Tax, new ReportQuery { Search = new string('a', 101) }).Keys);

    [Fact]
    public void The_description_names_the_period_branch_and_filters()
    {
        var r = Parse(ReportKinds.DeliveryPerformance, new ReportQuery { From = "2026-12-01", To = "2026-12-10", ServiceType = "SameDay", GroupBy = "destination" })
            .WithBranch(Guid.NewGuid(), "Gurugram");
        Assert.Equal("Delivery date 01 Dec 2026 – 10 Dec 2026 · Gurugram · Same day · By destination city", r.Describe());
    }

    private sealed class FixedTime(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }
}

public sealed class ReportTableTests
{
    private static readonly OperationsClock Clock = new(TimeProvider.System, Options.Create(new OperationsOptions()));

    [Fact]
    public void Cells_use_invariant_forms()
    {
        Assert.Equal("1234.50", ReportCell.Money(1234.5m));
        Assert.Equal("0.01", ReportCell.Money(0.005m));
        Assert.Equal("12.346", ReportCell.Decimal(12.3456m));
        Assert.Equal("66.7", ReportCell.Percent(2, 3));
        Assert.Null(ReportCell.Percent(0, 0));
        Assert.Equal("2026-12-31", ReportCell.Date(new DateOnly(2026, 12, 31)));
        var india = new OperationsClock(TimeProvider.System, Options.Create(new OperationsOptions { TimeZone = "Asia/Kolkata" }));
        Assert.Equal("2026-12-13 01:30", ReportCell.LocalDateTime(new DateTime(2026, 12, 12, 20, 0, 0, DateTimeKind.Utc), india));
    }

    [Fact]
    public void Rows_must_match_the_columns()
    {
        var t = new ReportTable().Column("a", "A").Column("b", "B", ReportColumnTypes.Integer);
        Assert.Throws<InvalidOperationException>(() => t.Row("only one"));
        Assert.Throws<InvalidOperationException>(() => t.Total("x", "1", "extra"));
    }

    [Fact]
    public void Summaries_are_paged_after_aggregation_and_lists_keep_their_sql_page()
    {
        var definition = ReportCatalog.Find(ReportKinds.DailyBookings)!;
        var request = new ReportRequest { Definition = definition, Page = 2, PageSize = 2 };
        var t = new ReportTable().Column("n", "N", ReportColumnTypes.Integer);
        for (var i = 1; i <= 5; i++) t.Row(i.ToString());
        var result = t.ToResult(request, Clock, "Test");
        Assert.Equal(5, result.TotalRows);
        Assert.Equal(["3", "4"], result.Rows.Select(r => r[0]));

        var paged = new ReportTable { TotalRowCount = 40 }.Column("n", "N");
        paged.Row("already page 2");
        var listResult = paged.ToResult(request, Clock, "Test");
        Assert.Equal(40, listResult.TotalRows);
        Assert.Single(listResult.Rows);
    }
}

public sealed class ReportFileWriterTests
{
    private static ReportResultDto Sample(int rows = 3) => new(
        "daily-bookings", "Daily booking report", "Booking date 01 Dec 2026 – 03 Dec 2026 · All branches", new DateOnly(2026, 12, 1), new DateOnly(2026, 12, 3),
        null, new DateTime(2026, 12, 12, 10, 0, 0, DateTimeKind.Utc), "IST",
        [
            new("name", "Customer", ReportColumnTypes.Text), new("count", "Shipments", ReportColumnTypes.Integer),
            new("amount", "Charges", ReportColumnTypes.Money), new("rate", "On-time rate", ReportColumnTypes.Percent),
            new("date", "Date", ReportColumnTypes.Date), new("at", "Booked", ReportColumnTypes.DateTime),
        ],
        [.. Enumerable.Range(1, rows).Select(i => new List<string?> { i == 1 ? "=SUM(A1:A9)" : $"Saffron Foods ₹ {i}", i.ToString(), $"{i}234.50", i == 2 ? null : "95.4", "2026-12-01", "2026-12-01 14:05" })],
        ["Total", rows.ToString(), "9999.99", "90.0", null, null],
        [new("Bookings", "3", ReportColumnTypes.Integer)], 1, rows, rows, "A note.");

    [Fact]
    public void Csv_has_header_rows_and_totals_with_formulas_neutralised()
    {
        var text = Encoding.UTF8.GetString(new CsvReportWriter().Write(Sample()));
        var lines = text.TrimStart('﻿').Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Equal("Customer,Shipments,Charges,On-time rate (%),Date,Booked", lines[0]);
        Assert.StartsWith("'=SUM(A1:A9),1,1234.50,95.4,2026-12-01,2026-12-01 14:05", lines[1]);
        Assert.Equal("Total,3,9999.99,90.0,,", lines[^1]);
        Assert.Equal(5, lines.Length);
    }

    [Fact]
    public void Excel_workbook_has_typed_cells_frozen_header_and_no_formulas()
    {
        var bytes = new XlsxReportWriter().Write(Sample());
        using var zip = new ZipArchive(new MemoryStream(bytes));
        string Read(string name) { using var r = new StreamReader(zip.GetEntry(name)!.Open()); return r.ReadToEnd(); }
        var sheet = Read("xl/worksheets/sheet1.xml");
        Assert.Contains("Daily booking report", sheet);
        Assert.Contains("state=\"frozen\"", sheet);
        Assert.Contains("<x:autoFilter ref=\"A4:F7\"", sheet);
        Assert.DoesNotContain("<x:f>", sheet);
        // Shipments in B5 is a number, not text; the formula-looking name is inline text.
        Assert.Matches("<x:c r=\"B5\"[^>]*t=\"n\"[^>]*><x:v>1</x:v>", sheet);
        Assert.Contains("=SUM(A1:A9)</x:t>", sheet);
        Assert.Contains("<x:v>46357</x:v>", sheet); // 2026-12-01 as a spreadsheet date serial
        Assert.Contains("Daily booking report", Read("xl/workbook.xml"));
    }

    [Fact]
    public void Pdf_is_a_landscape_document_with_the_embedded_font()
    {
        var bytes = new PdfReportWriter().Write(Sample(60));
        var text = Encoding.Latin1.GetString(bytes);
        Assert.StartsWith("%PDF-", text);
        Assert.Matches(@"/BaseFont/[A-Z]{6}\+Noto#20Sans", text); // subset of the embedded Noto Sans
        Assert.Contains("/MediaBox[0 0 595.276 841.89]", text); // six columns: portrait
        var wide = Sample() with { Columns = [.. Sample().Columns, new("x", "X", ReportColumnTypes.Text), new("y", "Y", ReportColumnTypes.Text)], Rows = [], Totals = null };
        Assert.Contains("/MediaBox[0 0 841.89 595.276]", Encoding.Latin1.GetString(new PdfReportWriter().Write(wide)));
    }

    [Theory]
    [InlineData("1234567.5", ReportColumnTypes.Money, "₹12,34,567.50")]
    [InlineData("-20", ReportColumnTypes.Money, "-₹20.00")]
    [InlineData("1234567", ReportColumnTypes.Integer, "12,34,567")]
    [InlineData("95.4", ReportColumnTypes.Percent, "95.4%")]
    [InlineData("2026-12-01", ReportColumnTypes.Date, "01 Dec 2026")]
    [InlineData("2026-12-01 14:05", ReportColumnTypes.DateTime, "01 Dec 2026 14:05")]
    [InlineData("plain", ReportColumnTypes.Text, "plain")]
    [InlineData(null, ReportColumnTypes.Money, "")]
    public void Pdf_cells_are_formatted_for_reading(string? value, string type, string expected) => Assert.Equal(expected, PdfReportWriter.Display(value, type));

    [Fact]
    public void File_names_carry_the_report_and_its_dates()
    {
        Assert.Equal("daily-bookings-2026-12-01-to-2026-12-03.xlsx", ReportFiles.FileName(Sample(), "xlsx", new DateOnly(2026, 12, 12)));
        Assert.Equal("daily-bookings-2026-12-12.csv", ReportFiles.FileName(Sample() with { From = null, To = null }, "csv", new DateOnly(2026, 12, 12)));
    }
}

public sealed class ReportFormatTests
{
    [Theory]
    [InlineData("1234567.5", ReportColumnTypes.Money, "₹12,34,567.50")]
    [InlineData("1234567", ReportColumnTypes.Integer, "12,34,567")]
    [InlineData("1234.5", ReportColumnTypes.Decimal, "1,234.5")]
    [InlineData("66.7", ReportColumnTypes.Percent, "66.7%")]
    [InlineData("2026-12-01", ReportColumnTypes.Date, "01 Dec 2026")]
    [InlineData("2026-12-01 14:05", ReportColumnTypes.DateTime, "01 Dec 2026, 14:05")]
    [InlineData("Saffron Foods", ReportColumnTypes.Text, "Saffron Foods")]
    [InlineData(null, ReportColumnTypes.Percent, "—")]
    [InlineData("not a number", ReportColumnTypes.Money, "not a number")]
    public void Portal_cells_use_indian_grouping_and_readable_dates(string? value, string type, string expected) => Assert.Equal(expected, ReportFormat.Cell(value, type));
}
