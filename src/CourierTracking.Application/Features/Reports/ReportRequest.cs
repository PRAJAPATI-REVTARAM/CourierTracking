using System.Globalization;
using CourierTracking.Application.Features.Dashboard;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Reports;

/// <summary>A report run with validated filters. Filters a report does not offer are ignored.</summary>
public sealed record ReportRequest
{
    public const int DefaultPageSize = 50;
    public const int MaxPageSize = 200;
    public const int MaxSearchLength = 100;

    public required ReportDefinition Definition { get; init; }
    /// <summary>The business-local period, or null for snapshot reports (pending, delayed).</summary>
    public DashboardRange? Range { get; init; }
    /// <summary>The branch asked for. The caller's scope decides the branch actually used (<see cref="WithBranch"/>).</summary>
    public Guid? BranchId { get; init; }
    public string? BranchName { get; init; }
    public ShipmentStatus? Status { get; init; }
    public ServiceType? ServiceType { get; init; }
    public PaymentMode? PaymentMode { get; init; }
    public CodStatus? CodStatus { get; init; }
    public ReturnReason? ReturnReason { get; init; }
    public string? Search { get; init; }
    public string? GroupBy { get; init; }
    public string? Role { get; init; }
    public bool IncludeVoid { get; init; }
    public int Page { get; init; } = 1;
    public int PageSize { get; init; } = DefaultPageSize;

    public DateTime StartUtc => Range?.StartUtc ?? DateTime.MinValue;
    public DateTime EndUtc => Range?.EndUtc ?? DateTime.MaxValue;

    public ReportRequest WithBranch(Guid? branchId, string? branchName) => this with { BranchId = branchId, BranchName = branchName };

    /// <summary>The filters in words, for the report heading and exports.</summary>
    public string Describe()
    {
        var parts = new List<string>();
        if (Range is not null) parts.Add($"{Definition.DateBasis} {Range.From.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)} – {Range.To.ToString("dd MMM yyyy", CultureInfo.InvariantCulture)}");
        else parts.Add("Current position");
        parts.Add(BranchName ?? "All branches");
        if (Status is { } s) parts.Add(ReportLabels.Status(s));
        if (ServiceType is { } st) parts.Add(ReportLabels.Service(st));
        if (PaymentMode is { } pm) parts.Add(ReportLabels.Payment(pm));
        if (CodStatus is { } cs) parts.Add(ReportLabels.Cod(cs));
        if (ReturnReason is { } rr) parts.Add(ReportLabels.Return(rr));
        if (Role is ReportCatalog.RolePickup) parts.Add("Pickup staff");
        if (Role is ReportCatalog.RoleDelivery) parts.Add("Delivery agents");
        if (Definition.GroupByOptions.FirstOrDefault(o => o.Value == GroupBy) is { } g) parts.Add("By " + g.Label.ToLowerInvariant());
        if (IncludeVoid) parts.Add("Including void invoices");
        if (Search is not null) parts.Add($"Matching “{Search}”");
        return string.Join(" · ", parts);
    }

    public static bool TryParse(ReportDefinition definition, ReportQuery query, OperationsClock clock, out ReportRequest request, out Dictionary<string, string[]> errors)
    {
        errors = [];
        request = null!;
        var d = definition;

        DashboardRange? range = null;
        if (d.Has(ReportFilters.Period))
        {
            var hasFrom = !string.IsNullOrWhiteSpace(query.From);
            var hasTo = !string.IsNullOrWhiteSpace(query.To);
            DateOnly? from = null, to = null;
            if (hasFrom) { if (TryDate(query.From!, out var f)) from = f; else errors["from"] = ["Use a date in the form yyyy-MM-dd."]; }
            if (hasTo) { if (TryDate(query.To!, out var t)) to = t; else errors["to"] = ["Use a date in the form yyyy-MM-dd."]; }
            if (!errors.ContainsKey("from") && !errors.ContainsKey("to"))
            {
                // No dates: the last 30 days. Only a start: up to today. Only an end: that single day.
                string preset = DashboardPeriods.Last30Days;
                DateOnly? start = null, end = null;
                if (hasFrom || hasTo) (preset, start, end) = (DashboardPeriods.Custom, from ?? to, to ?? clock.Today);
                if (!DashboardPeriods.TryResolve(preset, start, end, clock, out var resolved, out var error)) errors["period"] = [error!];
                else range = resolved;
            }
        }

        ShipmentStatus? status = null;
        if (d.Has(ReportFilters.Status) && !string.IsNullOrWhiteSpace(query.Status))
        {
            if (Enum.TryParse<ShipmentStatus>(query.Status.Trim(), true, out var s) && d.StatusOptions.Any(o => o.Value == s.ToString())) status = s;
            else errors["status"] = ["This status is not available in this report."];
        }

        var service = Parse<ServiceType>(d.Has(ReportFilters.ServiceType), query.ServiceType, "serviceType", "Unknown service type.", errors);
        var payment = Parse<PaymentMode>(d.Has(ReportFilters.PaymentMode), query.PaymentMode, "paymentMode", "Unknown payment mode.", errors);
        var cod = Parse<CodStatus>(d.Has(ReportFilters.CodStatus), query.CodStatus, "codStatus", "Unknown COD status.", errors);
        var reason = Parse<ReturnReason>(d.Has(ReportFilters.ReturnReason), query.ReturnReason, "returnReason", "Unknown return reason.", errors);

        string? groupBy = null;
        if (d.Has(ReportFilters.GroupBy))
        {
            groupBy = string.IsNullOrWhiteSpace(query.GroupBy) ? d.GroupByOptions[0].Value : query.GroupBy.Trim().ToLowerInvariant();
            if (d.GroupByOptions.All(o => o.Value != groupBy)) errors["groupBy"] = [$"Group by one of: {string.Join(", ", d.GroupByOptions.Select(o => o.Value))}."];
        }

        string? role = null;
        if (d.Has(ReportFilters.Role) && !string.IsNullOrWhiteSpace(query.Role))
        {
            role = query.Role.Trim().ToLowerInvariant();
            if (role is not (ReportCatalog.RolePickup or ReportCatalog.RoleDelivery)) errors["role"] = ["Use pickup or delivery."];
        }

        string? search = null;
        if (d.Has(ReportFilters.Search) && !string.IsNullOrWhiteSpace(query.Search))
        {
            search = query.Search.Trim();
            if (search.Length > MaxSearchLength) errors["search"] = [$"Search for at most {MaxSearchLength} characters."];
        }

        var page = query.Page ?? 1;
        var pageSize = query.PageSize ?? DefaultPageSize;
        if (page < 1) errors["page"] = ["The page must be 1 or more."];
        if (pageSize is < 1 or > MaxPageSize) errors["pageSize"] = [$"The page size must be between 1 and {MaxPageSize}."];

        if (errors.Count > 0) return false;
        request = new ReportRequest
        {
            Definition = d, Range = range, BranchId = d.Has(ReportFilters.Branch) ? query.BranchId : null,
            Status = status, ServiceType = service, PaymentMode = payment, CodStatus = cod, ReturnReason = reason,
            Search = search, GroupBy = groupBy, Role = role, IncludeVoid = d.Has(ReportFilters.IncludeVoid) && query.IncludeVoid == true,
            Page = page, PageSize = pageSize,
        };
        return true;
    }

    private static bool TryDate(string value, out DateOnly date) =>
        DateOnly.TryParseExact(value.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date);

    private static T? Parse<T>(bool offered, string? value, string key, string message, Dictionary<string, string[]> errors) where T : struct, Enum
    {
        if (!offered || string.IsNullOrWhiteSpace(value)) return null;
        // Enum.TryParse also accepts numbers; only names are valid here.
        if (Enum.TryParse<T>(value.Trim(), true, out var parsed) && Enum.IsDefined(parsed) && !int.TryParse(value, out _)) return parsed;
        errors[key] = [message];
        return null;
    }
}
