using CourierTracking.Contracts.Api;
using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Reports;

/// <summary>One report: what it shows, which filters it takes and who may run it.</summary>
public sealed record ReportDefinition(
    string Kind,
    string Title,
    string Group,
    string Description,
    string? DateBasis,
    IReadOnlyList<string> Filters,
    IReadOnlyList<ReportOptionDto> GroupByOptions,
    IReadOnlyList<ReportOptionDto> StatusOptions,
    bool AdminOnly = false)
{
    public bool Has(string filter) => Filters.Contains(filter);

    public ReportDefinitionDto ToDto()
    {
        var choices = new Dictionary<string, List<ReportOptionDto>>();
        if (Has(ReportFilters.Status)) choices[ReportFilters.Status] = [.. StatusOptions];
        if (Has(ReportFilters.GroupBy)) choices[ReportFilters.GroupBy] = [.. GroupByOptions];
        if (Has(ReportFilters.ServiceType)) choices[ReportFilters.ServiceType] = Options<ServiceType>(ReportLabels.Service);
        if (Has(ReportFilters.PaymentMode)) choices[ReportFilters.PaymentMode] = Options<PaymentMode>(ReportLabels.Payment);
        if (Has(ReportFilters.CodStatus)) choices[ReportFilters.CodStatus] = Options<CodStatus>(ReportLabels.Cod);
        if (Has(ReportFilters.ReturnReason)) choices[ReportFilters.ReturnReason] = Options<ReturnReason>(ReportLabels.Return);
        if (Has(ReportFilters.Role)) choices[ReportFilters.Role] = [new(ReportCatalog.RolePickup, "Pickup staff"), new(ReportCatalog.RoleDelivery, "Delivery agents")];
        return new(Kind, Title, Group, Description, DateBasis, [.. Filters], [.. GroupByOptions], [.. StatusOptions], choices);
    }

    private static List<ReportOptionDto> Options<T>(Func<T, string> label) where T : struct, Enum =>
        [.. Enum.GetValues<T>().Select(v => new ReportOptionDto(v.ToString(), label(v)))];
}

/// <summary>
/// The reports of master specification §13. Administrators see every branch; branch managers see their own branch only.
/// The audit activity report is for administrators.
/// </summary>
public static class ReportCatalog
{
    public const string GroupOperations = "Operations";
    public const string GroupPerformance = "Performance";
    public const string GroupFinance = "Finance";
    public const string GroupCustomers = "Customers";
    public const string GroupCompliance = "Compliance";

    public const string GroupByService = "service";
    public const string GroupByDestination = "destination";
    public const string GroupByBranch = "branch";
    public const string GroupByDay = "day";
    public const string GroupByMonth = "month";

    public const string RolePickup = "pickup";
    public const string RoleDelivery = "delivery";

    private static readonly ReportOptionDto[] NoOptions = [];

    private static ReportOptionDto Option(ShipmentStatus status) => new(status.ToString(), ReportLabels.Status(status));

    /// <summary>Statuses a shipment can have while it is still open (not delivered, cancelled or returned).</summary>
    public static readonly IReadOnlyList<ShipmentStatus> OpenStatuses =
    [
        ShipmentStatus.Booked, ShipmentStatus.PickupScheduled, ShipmentStatus.PickupFailed, ShipmentStatus.PickedUp,
        ShipmentStatus.ReceivedAtOrigin, ShipmentStatus.InTransit, ShipmentStatus.ArrivedAtDestination, ShipmentStatus.OutForDelivery,
        ShipmentStatus.DeliveryFailed, ShipmentStatus.OnHold, ShipmentStatus.AddressIssue, ShipmentStatus.Damaged, ShipmentStatus.Lost,
        ShipmentStatus.ReturnInitiated,
    ];

    public static readonly IReadOnlyList<ReportDefinition> All =
    [
        new(ReportKinds.DailyBookings, "Daily booking report", GroupOperations,
            "Bookings per day: packages, chargeable weight, payment mix, COD value and charges.",
            "Booking date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.ServiceType, ReportFilters.PaymentMode], NoOptions, NoOptions),
        new(ReportKinds.ShipmentStatus, "Shipment status report", GroupOperations,
            "Shipments booked in the period, counted by their current status.",
            "Booking date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.ServiceType, ReportFilters.PaymentMode], NoOptions, NoOptions),
        new(ReportKinds.PendingDeliveries, "Pending delivery report", GroupOperations,
            "Every open shipment not yet delivered, oldest expected date first, with its age, attempts and delivery agent.",
            null, [ReportFilters.Branch, ReportFilters.Status, ReportFilters.ServiceType, ReportFilters.PaymentMode, ReportFilters.Search],
            NoOptions, [.. OpenStatuses.Select(Option)]),
        new(ReportKinds.DelayedShipments, "Delayed shipment report", GroupOperations,
            "Open shipments whose expected delivery date has passed, most overdue first.",
            null, [ReportFilters.Branch, ReportFilters.Status, ReportFilters.ServiceType, ReportFilters.Search],
            NoOptions, [.. OpenStatuses.Select(Option)]),
        new(ReportKinds.Returns, "Return shipment report", GroupOperations,
            "Shipments whose return to the sender started in the period, with the reason and progress.",
            "Return start date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.Status, ReportFilters.ReturnReason, ReportFilters.Search],
            NoOptions, [Option(ShipmentStatus.ReturnInitiated), Option(ShipmentStatus.Returned)]),
        new(ReportKinds.DeliveryPerformance, "Delivery performance report", GroupPerformance,
            "Deliveries in the period: on-time rate, average transit time and first-attempt success.",
            "Delivery date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.ServiceType, ReportFilters.GroupBy],
            [new(GroupByService, "Service type"), new(GroupByDestination, "Destination city"), new(GroupByBranch, "Booking branch")], NoOptions),
        new(ReportKinds.BranchPerformance, "Branch performance report", GroupPerformance,
            "Per branch: bookings, deliveries, on-time rate, open and delayed shipments, returns, invoicing and COD collected.",
            "Booking, delivery and invoice dates", [ReportFilters.Period, ReportFilters.Branch], NoOptions, NoOptions),
        new(ReportKinds.StaffPerformance, "Staff performance report", GroupPerformance,
            "Per pickup staff member and delivery agent: pickups, delivery attempts, success rate and COD collected.",
            "Attempt date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.Role], NoOptions, NoOptions),
        new(ReportKinds.Revenue, "Revenue report", GroupFinance,
            "Invoiced value, tax, money received, refunds and adjustments, and what is still outstanding. Void invoices are left out.",
            "Invoice date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.GroupBy],
            [new(GroupByDay, "Day"), new(GroupByMonth, "Month"), new(GroupByBranch, "Branch")], NoOptions),
        new(ReportKinds.CodCollections, "COD collection report", GroupFinance,
            "Cash collected on delivery in the period: who holds it, when it was handed in and remitted.",
            "Collection date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.CodStatus, ReportFilters.Search], NoOptions, NoOptions),
        new(ReportKinds.Tax, "Tax report", GroupFinance,
            "Invoices issued in the period with taxable value and CGST, SGST and IGST, for filing returns.",
            "Invoice date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.IncludeVoid, ReportFilters.Search], NoOptions, NoOptions),
        new(ReportKinds.CustomerShipments, "Customer shipment report", GroupCustomers,
            "Shipments per customer account, and per sender for walk-in bookings, with outcomes, COD value and charges.",
            "Booking date", [ReportFilters.Period, ReportFilters.Branch, ReportFilters.Search], NoOptions, NoOptions),
        new(ReportKinds.Outstanding, "Outstanding payments report", GroupCustomers,
            "Unpaid invoices per customer as of today, by how long they are overdue, with each account's credit limit.",
            null, [ReportFilters.Branch, ReportFilters.Search], NoOptions, NoOptions),
        new(ReportKinds.AuditActivity, "Audit activity report", GroupCompliance,
            "Audit log entries in the period, counted per person and action. Open the audit log for individual entries.",
            "Date", [ReportFilters.Period, ReportFilters.Search], NoOptions, NoOptions, AdminOnly: true),
    ];

    private static readonly Dictionary<string, ReportDefinition> ByKind = All.ToDictionary(d => d.Kind, StringComparer.OrdinalIgnoreCase);

    /// <summary>Also accepts "shipments" (the master specification's GET /api/v1/reports/shipments) for the shipment status report.</summary>
    public static ReportDefinition? Find(string? kind) =>
        kind is null ? null
        : string.Equals(kind, "shipments", StringComparison.OrdinalIgnoreCase) ? ByKind[ReportKinds.ShipmentStatus]
        : ByKind.GetValueOrDefault(kind);

    public static IEnumerable<ReportDefinition> AvailableTo(bool isAdmin) => All.Where(d => isAdmin || !d.AdminOnly);
}
