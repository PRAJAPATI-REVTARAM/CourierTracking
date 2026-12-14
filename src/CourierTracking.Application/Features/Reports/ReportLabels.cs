using CourierTracking.Domain;

namespace CourierTracking.Application.Features.Reports;

/// <summary>Staff-facing names for enum values in reports and exports (the same wording the portal uses).</summary>
public static class ReportLabels
{
    public static string Status(ShipmentStatus status) => status switch
    {
        ShipmentStatus.PickupScheduled => "Pickup scheduled",
        ShipmentStatus.PickupFailed => "Pickup failed",
        ShipmentStatus.PickedUp => "Picked up",
        ShipmentStatus.ReceivedAtOrigin => "At origin hub",
        ShipmentStatus.InTransit => "In transit",
        ShipmentStatus.ArrivedAtDestination => "At destination branch",
        ShipmentStatus.OutForDelivery => "Out for delivery",
        ShipmentStatus.DeliveryFailed => "Delivery failed",
        ShipmentStatus.OnHold => "On hold",
        ShipmentStatus.AddressIssue => "Address issue",
        ShipmentStatus.Lost => "Lost / investigating",
        ShipmentStatus.ReturnInitiated => "Returning to sender",
        ShipmentStatus.Returned => "Returned to sender",
        _ => status.ToString(),
    };

    public static string Service(ServiceType service) => service == ServiceType.SameDay ? "Same day" : service.ToString();

    public static string Payment(PaymentMode mode) => mode switch
    {
        PaymentMode.CashOnDelivery => "Cash on delivery",
        PaymentMode.ToPay => "To pay",
        _ => mode.ToString(),
    };

    public static string Cod(CodStatus status) => status switch
    {
        CodStatus.Collected => "With agent",
        CodStatus.Deposited => "At branch",
        _ => "Remitted",
    };

    public static string Invoice(InvoiceStatus status) => status == InvoiceStatus.PartiallyPaid ? "Partly paid" : status.ToString();

    public static string Return(ReturnReason reason) => reason switch
    {
        ReturnReason.RecipientRefused => "Recipient refused",
        ReturnReason.MaxAttemptsReached => "Delivery attempts used up",
        ReturnReason.AddressUnresolved => "Address could not be resolved",
        ReturnReason.SenderRequested => "Sender requested",
        _ => reason.ToString(),
    };

    public static string Role(string? role) => role switch
    {
        "BranchManager" => "Branch manager",
        "DeliveryAgent" => "Delivery agent",
        "Staff" => "Pickup staff",
        null or "" => "—",
        _ => role,
    };
}
