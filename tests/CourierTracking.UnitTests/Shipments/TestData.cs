using CourierTracking.Contracts.Api;
using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Shipments;

internal static class TestData
{
    public static readonly ShipmentRoute Route = new("Gurugram, Haryana, India", "Jaipur, Rajasthan, India", Guid.NewGuid(), Guid.NewGuid());

    public static ShipmentDetailsInput Input(PaymentMode payment = PaymentMode.Prepaid, decimal cod = 0m, ShipmentRoute? route = null, int pieces = 2) => new(
        ShipmentType.Parcel, ServiceType.Express, TransportMode.Surface, "PO-7781", new DateOnly(2026, 12, 15),
        ContactDetails.Create("Asha Rao", "Rao Textiles", "+91 98100 12345", "asha@example.com", "12 MG Road", null, "122001"),
        ContactDetails.Create("Vikram Singh", null, "9829012345", null, "45 Civil Lines", "Near Clock Tower", "302001"),
        route ?? Route,
        PackageDetails.Create(PackageType.Box, "Fabric samples", pieces, 5m, 40m, 30m, 20m, 2500m, false, null, WeightRules.Standard),
        payment, cod);

    public static Shipment Booked() => Shipment.Book("CRX2026000042", Input(), Guid.NewGuid(), "user-1");

    public static ShipmentFormRequest Form(Action<FormBuilder>? change = null)
    {
        var b = new FormBuilder();
        change?.Invoke(b);
        return b.Build();
    }

    internal sealed class FormBuilder
    {
        public string ShipmentType = "Parcel", ServiceType = "Express", TransportMode = "Surface", PaymentMode = "Prepaid", PackageType = "Box";
        public string SenderMobile = "+91 98100 12345", SenderEmail = "asha@example.com", ReceiverPostal = "302001";
        public decimal CodAmount, Weight = 5m;
        public decimal? Length = 40m, Width = 30m, Height = 20m;
        public int Count = 2;

        public ShipmentFormRequest Build() => new(ShipmentType, ServiceType, TransportMode, "PO-7781", new DateOnly(2026, 12, 15), null, Guid.NewGuid(), Guid.NewGuid(),
            new ContactDto("Asha Rao", "Rao Textiles", SenderMobile, SenderEmail, "12 MG Road", null, "122001"),
            new ContactDto("Vikram Singh", null, "9829012345", null, "45 Civil Lines", null, ReceiverPostal),
            new PackageDto(PackageType, "Fabric samples", Count, Weight, Length, Width, Height, 2500m, false, null),
            PaymentMode, CodAmount);
    }
}
