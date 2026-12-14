namespace CourierTracking.Contracts.Api;

/// <summary>The reports of master specification §13. Each is a table with typed columns, so one viewer and one set of exporters serve all of them.</summary>
public static class ReportKinds
{
    public const string DailyBookings = "daily-bookings";
    public const string ShipmentStatus = "shipment-status";
    public const string PendingDeliveries = "pending-deliveries";
    public const string DeliveryPerformance = "delivery-performance";
    public const string BranchPerformance = "branch-performance";
    public const string StaffPerformance = "staff-performance";
    public const string Revenue = "revenue";
    public const string CodCollections = "cod-collections";
    public const string DelayedShipments = "delayed-shipments";
    public const string Returns = "returns";
    public const string CustomerShipments = "customer-shipments";
    public const string Tax = "tax";
    public const string AuditActivity = "audit-activity";
    /// <summary>Phase 11: unpaid invoices per customer by age (§11 outstanding payment reports).</summary>
    public const string Outstanding = "outstanding";

    public static readonly IReadOnlyList<string> All =
    [
        DailyBookings, ShipmentStatus, PendingDeliveries, DeliveryPerformance, BranchPerformance, StaffPerformance,
        Revenue, CodCollections, DelayedShipments, Returns, CustomerShipments, Tax, AuditActivity, Outstanding,
    ];
}

/// <summary>
/// How a column's cells are written. Cells travel as invariant strings so every client and exporter reads them the same way:
/// Integer "1234", Decimal "12.345", Money "1234.50", Percent "95.4" (0–100), Date "2026-12-31",
/// DateTime "2026-12-31 14:05" (already in the business time zone), Text as is.
/// </summary>
public static class ReportColumnTypes
{
    public const string Text = "text";
    public const string Integer = "integer";
    public const string Decimal = "decimal";
    public const string Money = "money";
    public const string Percent = "percent";
    public const string Date = "date";
    public const string DateTime = "datetime";

    public static bool IsNumeric(string type) => type is Integer or Decimal or Money or Percent;
}

/// <summary>Filters a report may offer. The catalog says which ones each report uses.</summary>
public static class ReportFilters
{
    public const string Period = "period";
    public const string Branch = "branch";
    public const string Status = "status";
    public const string ServiceType = "serviceType";
    public const string PaymentMode = "paymentMode";
    public const string Search = "search";
    public const string GroupBy = "groupBy";
    public const string Role = "role";
    public const string CodStatus = "codStatus";
    public const string ReturnReason = "returnReason";
    public const string IncludeVoid = "includeVoid";
}

public sealed record ReportOptionDto(string Value, string Label);

/// <param name="DateBasis">What the date range applies to (e.g. "Booking date"), or null when the report is a current snapshot.</param>
/// <param name="Choices">The values each list filter accepts, keyed by filter name (<see cref="ReportFilters"/>), e.g. serviceType → Express.</param>
public sealed record ReportDefinitionDto(
    string Kind,
    string Title,
    string Group,
    string Description,
    string? DateBasis,
    List<string> Filters,
    List<ReportOptionDto> GroupByOptions,
    List<ReportOptionDto> StatusOptions,
    Dictionary<string, List<ReportOptionDto>> Choices);

public sealed record ReportColumnDto(string Key, string Label, string Type);

public sealed record ReportStatDto(string Label, string? Value, string Type);

/// <param name="Subtitle">The filters in words, e.g. "Booking date 01 Dec 2026 – 31 Dec 2026 · Express".</param>
/// <param name="Rows">This page's rows; each cell is formatted as its column type says (<see cref="ReportColumnTypes"/>).</param>
/// <param name="Totals">Totals over every matching row (not just this page), or null when totals make no sense.</param>
/// <param name="Note">How the figures are calculated, when that is not obvious.</param>
public sealed record ReportResultDto(
    string Kind,
    string Title,
    string Subtitle,
    DateOnly? From,
    DateOnly? To,
    string? BranchName,
    DateTime GeneratedUtc,
    string ZoneLabel,
    List<ReportColumnDto> Columns,
    List<List<string?>> Rows,
    List<string?>? Totals,
    List<ReportStatDto> Summary,
    int Page,
    int PageSize,
    int TotalRows,
    string? Note);

/// <summary>Query string of GET /api/v1/reports/{kind} and its export. Dates are business-local days, yyyy-MM-dd.</summary>
public sealed class ReportQuery
{
    public string? From { get; set; }
    public string? To { get; set; }
    public Guid? BranchId { get; set; }
    public string? Status { get; set; }
    public string? ServiceType { get; set; }
    public string? PaymentMode { get; set; }
    public string? Search { get; set; }
    public string? GroupBy { get; set; }
    public string? Role { get; set; }
    public string? CodStatus { get; set; }
    public string? ReturnReason { get; set; }
    public bool? IncludeVoid { get; set; }
    public int? Page { get; set; }
    public int? PageSize { get; set; }
}

public static class ReportExportFormats
{
    public const string Csv = "csv";
    public const string Excel = "xlsx";
    public const string Pdf = "pdf";
    public static readonly IReadOnlyList<string> All = [Csv, Excel, Pdf];
}
