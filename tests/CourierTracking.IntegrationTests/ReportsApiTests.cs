using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 10 reports: who may run them, branch isolation, figures against the bookings made here, validation and exports.</summary>
public sealed class ReportsApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private HttpClient Admin() => fixture.CreateStaffClient(fixture.AdminId, "Admin");
    private HttpClient Manager() => fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");

    private async Task<ShipmentListItemDto> BookAsync(HttpClient client, string sender, Guid branchId, string paymentMode = "Prepaid", decimal cod = 0m)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/shipments", fixture.ShipmentForm(sender: sender, branchId: branchId, paymentMode: paymentMode, cod: cod), ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
    }

    private async Task<ReportResultDto> RunAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, ct);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
        return (await response.Content.ReadFromJsonAsync<ReportResultDto>(ct))!;
    }

    private static int Column(ReportResultDto report, string key) => report.Columns.FindIndex(c => c.Key == key);

    [Fact]
    public async Task Catalog_lists_every_report_for_admins_and_hides_the_audit_report_from_managers()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        using var manager = Manager();
        var all = (await admin.GetFromJsonAsync<List<ReportDefinitionDto>>("/api/v1/reports", ct))!;
        var managers = (await manager.GetFromJsonAsync<List<ReportDefinitionDto>>("/api/v1/reports", ct))!;

        Assert.Equal(ReportKinds.All.OrderBy(k => k), all.Select(d => d.Kind).OrderBy(k => k));
        Assert.DoesNotContain(managers, d => d.Kind == ReportKinds.AuditActivity);
        Assert.Equal(ReportKinds.All.Count - 1, managers.Count);

        // Each list filter comes with the values it accepts, so the portal never hard-codes them.
        var tax = all.Single(d => d.Kind == ReportKinds.Tax);
        Assert.False(tax.Choices.ContainsKey(ReportFilters.Status));
        var pending = all.Single(d => d.Kind == ReportKinds.PendingDeliveries);
        Assert.Equal(pending.StatusOptions, pending.Choices[ReportFilters.Status]);
        Assert.Contains(pending.Choices[ReportFilters.ServiceType], o => o is { Value: "SameDay", Label: "Same day" });
        Assert.Contains(all.Single(d => d.Kind == ReportKinds.CodCollections).Choices[ReportFilters.CodStatus], o => o is { Value: "Collected", Label: "With agent" });
        Assert.Equal(["pickup", "delivery"], all.Single(d => d.Kind == ReportKinds.StaffPerformance).Choices[ReportFilters.Role].Select(o => o.Value));

        using var forbidden = await manager.GetAsync("/api/v1/reports/audit-activity", ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Theory]
    [InlineData("Staff")]
    [InlineData("DeliveryAgent")]
    public async Task Field_roles_cannot_run_reports(string role)
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreateStaffClient(role == "Staff" ? fixture.PickupStaffId : fixture.DeliveryAgentId, role);
        using var catalog = await client.GetAsync("/api/v1/reports", ct);
        using var report = await client.GetAsync("/api/v1/reports/daily-bookings", ct);
        using var export = await client.GetAsync("/api/v1/reports/daily-bookings/export?format=csv", ct);
        Assert.Equal(HttpStatusCode.Forbidden, catalog.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, report.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, export.StatusCode);
    }

    [Fact]
    public async Task Daily_bookings_count_todays_bookings_per_branch_and_managers_only_see_their_own_branch()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        var before = await RunAsync(admin, $"/api/v1/reports/daily-bookings?branchId={fixture.OtherBranchId}");
        var beforeOwn = await RunAsync(admin, $"/api/v1/reports/daily-bookings?branchId={fixture.BranchId}");
        await BookAsync(admin, "Report Other Branch A", fixture.OtherBranchId, "CashOnDelivery", 1500m);
        await BookAsync(admin, "Report Other Branch B", fixture.OtherBranchId);

        var after = await RunAsync(admin, $"/api/v1/reports/daily-bookings?branchId={fixture.OtherBranchId}");
        int Total(ReportResultDto r, string key) => int.Parse(r.Totals![Column(r, key)]!);
        decimal Money(ReportResultDto r, string key) => decimal.Parse(r.Totals![Column(r, key)]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.Equal(Total(before, "bookings") + 2, Total(after, "bookings"));
        Assert.Equal(Total(before, "cod") + 1, Total(after, "cod"));
        Assert.Equal(Money(before, "codValue") + 1500m, Money(after, "codValue"));
        Assert.Equal(30, after.TotalRows); // last 30 days, one row per day, zero days included
        Assert.True(int.Parse(after.Rows[^1][Column(after, "bookings")]!) >= 2, "Today's row includes the two new bookings.");

        // The manager of the first branch asks for the other branch and still gets their own.
        using var manager = Manager();
        var managers = await RunAsync(manager, $"/api/v1/reports/daily-bookings?branchId={fixture.OtherBranchId}");
        var own = await RunAsync(admin, $"/api/v1/reports/daily-bookings?branchId={fixture.BranchId}");
        Assert.NotEqual(after.BranchName, managers.BranchName);
        Assert.Equal(own.BranchName, managers.BranchName);
        Assert.Equal(Total(own, "bookings"), Total(managers, "bookings"));
        Assert.Equal(Total(beforeOwn, "bookings"), Total(own, "bookings"));
    }

    [Fact]
    public async Task Pending_deliveries_page_on_the_server_and_total_over_every_page()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        for (var i = 0; i < 3; i++) await BookAsync(admin, $"Paging Sender {i}", fixture.BranchId, "CashOnDelivery", 100m);

        var first = await RunAsync(admin, $"/api/v1/reports/pending-deliveries?branchId={fixture.BranchId}&pageSize=2&page=1");
        var second = await RunAsync(admin, $"/api/v1/reports/pending-deliveries?branchId={fixture.BranchId}&pageSize=2&page=2");
        Assert.True(first.TotalRows >= 3);
        Assert.Equal(2, first.Rows.Count);
        Assert.Equal(first.TotalRows, second.TotalRows);
        Assert.Empty(first.Rows.Select(r => r[0]).Intersect(second.Rows.Select(r => r[0])));
        // The COD total covers every page, not just this one.
        var cod = decimal.Parse(first.Totals![^1]!, System.Globalization.CultureInfo.InvariantCulture);
        Assert.True(cod >= 300m);

        var searched = await RunAsync(admin, $"/api/v1/reports/pending-deliveries?search=Paging%20Sender%201");
        Assert.Equal(1, searched.TotalRows);
    }

    [Fact]
    public async Task Shipment_status_report_matches_the_database_and_the_specification_alias_works()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        await BookAsync(admin, "Status Report Sender", fixture.BranchId);
        var report = await RunAsync(admin, "/api/v1/reports/shipments");
        Assert.Equal(ReportKinds.ShipmentStatus, report.Kind);

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var since = DateTime.UtcNow.AddDays(-31);
        var bookedRecently = await db.Shipments.CountAsync(s => s.BookedUtc >= since, ct);
        var total = int.Parse(report.Totals![Column(report, "shipments")]!);
        Assert.InRange(total, 1, bookedRecently);
        Assert.Equal(total, report.Rows.Sum(r => int.Parse(r[Column(report, "shipments")]!)));
    }

    [Theory]
    [InlineData("/api/v1/reports/daily-bookings?from=2026-13-01", "from")]
    [InlineData("/api/v1/reports/daily-bookings?from=2020-01-01&to=2022-01-01", "period")]
    [InlineData("/api/v1/reports/pending-deliveries?status=Delivered", "status")]
    [InlineData("/api/v1/reports/revenue?groupBy=week", "groupBy")]
    [InlineData("/api/v1/reports/daily-bookings?pageSize=500", "pageSize")]
    [InlineData("/api/v1/reports/daily-bookings?serviceType=1", "serviceType")]
    public async Task Invalid_filters_are_rejected_with_field_errors(string path, string field)
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        using var response = await admin.GetAsync(path, ct);
        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Contains($"\"{field}\"", await response.Content.ReadAsStringAsync(ct));
    }

    [Fact]
    public async Task Unknown_reports_and_formats_are_refused()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        using var unknown = await admin.GetAsync("/api/v1/reports/not-a-report", ct);
        using var format = await admin.GetAsync("/api/v1/reports/daily-bookings/export?format=docx", ct);
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, format.StatusCode);
    }

    [Fact]
    public async Task Exports_produce_csv_excel_and_pdf_files_and_are_recorded_in_the_audit_log()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        await BookAsync(admin, "=HYPERLINK(\"http://example.com\")", fixture.BranchId);

        using var csv = await admin.GetAsync("/api/v1/reports/customer-shipments/export?format=csv", ct);
        Assert.Equal(HttpStatusCode.OK, csv.StatusCode);
        Assert.Equal("text/csv", csv.Content.Headers.ContentType!.MediaType);
        Assert.Matches(@"^customer-shipments-\d{4}-\d{2}-\d{2}-to-\d{4}-\d{2}-\d{2}\.csv$", csv.Content.Headers.ContentDisposition!.FileNameStar ?? csv.Content.Headers.ContentDisposition.FileName!.Trim('"'));
        var text = await csv.Content.ReadAsStringAsync(ct);
        Assert.StartsWith("Customer,Account,Shipments,", text.TrimStart('﻿'));
        Assert.Contains("Kapoor Textiles", text);

        using var xlsx = await admin.GetAsync("/api/v1/reports/daily-bookings/export?format=xlsx", ct);
        Assert.Equal(HttpStatusCode.OK, xlsx.StatusCode);
        var bytes = await xlsx.Content.ReadAsByteArrayAsync(ct);
        using (var zip = new ZipArchive(new MemoryStream(bytes)))
        {
            var sheet = zip.GetEntry("xl/worksheets/sheet1.xml");
            Assert.NotNull(sheet);
            using var reader = new StreamReader(sheet.Open());
            var xml = await reader.ReadToEndAsync(ct);
            Assert.Contains("Daily booking report", xml);
            Assert.DoesNotContain("<x:f>", xml); // no formulas
        }

        using var pdf = await admin.GetAsync("/api/v1/reports/tax/export?format=pdf", ct);
        Assert.Equal(HttpStatusCode.OK, pdf.StatusCode);
        Assert.Equal("application/pdf", pdf.Content.Headers.ContentType!.MediaType);
        var pdfBytes = await pdf.Content.ReadAsByteArrayAsync(ct);
        Assert.Equal("%PDF", System.Text.Encoding.ASCII.GetString(pdfBytes, 0, 4));

        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var exports = await db.AuditLogs.Where(a => a.Action == "Exported" && a.EntityType == "Report").Select(a => a.EntityId).ToListAsync(ct);
        Assert.Contains(ReportKinds.CustomerShipments, exports);
        Assert.Contains(ReportKinds.DailyBookings, exports);
        Assert.Contains(ReportKinds.Tax, exports);
    }

    [Fact]
    public async Task Csv_export_neutralises_formulas_in_customer_names()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        var form = fixture.ShipmentForm(sender: "=1+1 Formula") with { Sender = new ContactDto("=1+1 Formula", null, "+91 98100 99999", null, "1 Test Road", null, "122001") };
        using var created = await admin.PostAsJsonAsync("/api/v1/shipments", form, ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);

        using var csv = await admin.GetAsync("/api/v1/reports/customer-shipments/export?format=csv&search=Formula", ct);
        var text = await csv.Content.ReadAsStringAsync(ct);
        Assert.Contains("'=1+1 Formula", text);
    }

    [Fact]
    public async Task Every_report_runs_for_admins_and_managers()
    {
        fixture.SkipIfUnavailable();
        using var admin = Admin();
        using var manager = Manager();
        await BookAsync(admin, "Every Report Sender", fixture.BranchId, "CashOnDelivery", 250m);
        foreach (var kind in ReportKinds.All)
        {
            var report = await RunAsync(admin, $"/api/v1/reports/{kind}");
            Assert.Equal(kind, report.Kind);
            Assert.All(report.Rows, row => Assert.Equal(report.Columns.Count, row.Count));
            if (report.Totals is { } totals) Assert.Equal(report.Columns.Count, totals.Count);
            if (kind != ReportKinds.AuditActivity) Assert.NotNull((await RunAsync(manager, $"/api/v1/reports/{kind}")).BranchName);
        }
    }
}
