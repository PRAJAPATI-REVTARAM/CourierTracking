using CourierTracking.Domain;
using static CourierTracking.Domain.ShipmentStatus;

namespace CourierTracking.UnitTests.Shipments;

public sealed class ShipmentDomainTests
{
    private static readonly IReadOnlySet<ShipmentStatus> BookedOnly = new HashSet<ShipmentStatus> { Booked };
    private static readonly IReadOnlySet<ShipmentStatus> BeforeTransit = new HashSet<ShipmentStatus> { Booked, PickedUp };

    [Fact]
    public void Booking_stores_details_and_records_the_booked_event()
    {
        var s = TestData.Booked();

        Assert.Equal(Booked, s.Status);
        Assert.Equal("Asha Rao", s.SenderName);
        Assert.Equal("Vikram Singh", s.Receiver.Name);
        Assert.Equal(ServiceType.Express, s.ServiceType);
        Assert.Equal(new DateOnly(2026, 12, 15), s.ExpectedDeliveryDate);
        Assert.Equal("user-1", s.CreatedByUserId);
        var booked = Assert.Single(s.Events);
        Assert.Equal(Booked, booked.Status);
        Assert.Equal("Gurugram, Haryana, India", booked.Location);
    }

    [Theory]
    [InlineData(PaymentMode.CashOnDelivery, 0)]
    [InlineData(PaymentMode.Prepaid, 150)]
    [InlineData(PaymentMode.ToPay, 150)]
    public void Cod_amount_must_match_payment_mode(PaymentMode mode, double cod)
    {
        Assert.Throws<DomainValidationException>(() => Shipment.Book("CRX2026000042", TestData.Input(mode, (decimal)cod), null, null));
    }

    [Fact]
    public void Cash_on_delivery_with_amount_is_accepted()
    {
        var s = Shipment.Book("CRX2026000042", TestData.Input(PaymentMode.CashOnDelivery, 1499.50m), null, null);
        Assert.Equal(1499.50m, s.CodAmount);
    }

    [Fact]
    public void Details_can_be_edited_while_booked()
    {
        var s = TestData.Booked();
        var changed = TestData.Input(PaymentMode.CashOnDelivery, 900m) with { ServiceType = ServiceType.SameDay };

        s.UpdateDetails(changed, BookedOnly);

        Assert.Equal(ServiceType.SameDay, s.ServiceType);
        Assert.Equal(PaymentMode.CashOnDelivery, s.PaymentMode);
        Assert.NotNull(s.UpdatedUtc);
        Assert.Single(s.Events); // editing never adds or removes tracking history
    }

    [Fact]
    public void Edit_outside_the_configured_statuses_is_rejected()
    {
        var s = TestData.Booked();
        s.Advance(PickedUp, "Gurugram", "Picked up");

        var ex = Assert.Throws<BusinessRuleException>(() => s.UpdateDetails(TestData.Input(), BookedOnly));
        Assert.Contains("picked up", ex.Message);
    }

    [Fact]
    public void After_pickup_details_can_change_when_configured_but_the_route_cannot()
    {
        var s = TestData.Booked();
        s.Advance(PickedUp, "Gurugram", "Picked up");

        s.UpdateDetails(TestData.Input(pieces: 3), BeforeTransit);
        Assert.Equal(3, s.Package.Count);

        var otherRoute = TestData.Route with { DestinationCity = "Delhi, Delhi, India", DestinationCityId = Guid.NewGuid() };
        Assert.Throws<BusinessRuleException>(() => s.UpdateDetails(TestData.Input(route: otherRoute), BeforeTransit));
    }

    [Fact]
    public void Terminal_shipments_are_never_editable_even_if_misconfigured()
    {
        var s = TestData.Booked();
        s.Cancel("Customer request", "Gurugram", BeforeTransit);
        var everything = Enum.GetValues<ShipmentStatus>().ToHashSet();

        Assert.Throws<BusinessRuleException>(() => s.UpdateDetails(TestData.Input(), everything));
    }

    [Fact]
    public void Cancel_records_internal_reason_and_a_cancelled_event()
    {
        var s = TestData.Booked();

        s.Cancel("  Customer changed their mind  ", "Gurugram", BeforeTransit);

        Assert.Equal(Cancelled, s.Status);
        Assert.Equal("Customer changed their mind", s.CancellationReason);
        Assert.NotNull(s.CancelledUtc);
        Assert.Equal(2, s.Events.Count);
        Assert.Equal("Shipment cancelled", s.Events.Last().Description); // the internal reason is not copied into tracking history
    }

    [Fact]
    public void Cancel_after_dispatch_is_rejected()
    {
        var s = TestData.Booked();
        s.Advance(PickedUp, "Gurugram", "Picked up");
        s.Advance(InTransit, "Gurugram Hub", "Dispatched");

        var everything = Enum.GetValues<ShipmentStatus>().ToHashSet();
        Assert.Throws<BusinessRuleException>(() => s.Cancel("Too late", "Jaipur", everything)); // the transition table forbids it
    }

    [Fact]
    public void Cancel_respects_a_narrower_policy()
    {
        var s = TestData.Booked();
        s.Advance(PickedUp, "Gurugram", "Picked up");

        Assert.Throws<BusinessRuleException>(() => s.Cancel("Reason", "Gurugram", BookedOnly));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    public void Cancel_requires_a_reason(string reason)
    {
        Assert.Throws<DomainValidationException>(() => TestData.Booked().Cancel(reason, "Gurugram", BeforeTransit));
    }

    [Fact]
    public void Business_rule_exceptions_remain_invalid_operation_exceptions_for_existing_callers()
    {
        var s = TestData.Booked();
        Assert.Throws<BusinessRuleException>(() => s.Advance(Delivered, "Jaipur", "Delivered"));
        Assert.IsAssignableFrom<InvalidOperationException>(new BusinessRuleException("x"));
    }

    [Fact]
    public void Legacy_create_still_produces_a_valid_booking()
    {
        var s = Shipment.Create("CRX2026000001", "Amit", "Neha", "Gurugram", "Delhi");
        Assert.Equal("Amit", s.SenderName);
        Assert.Equal(1, s.Package.Count);
        Assert.Equal(PaymentMode.Prepaid, s.PaymentMode);
    }
}
