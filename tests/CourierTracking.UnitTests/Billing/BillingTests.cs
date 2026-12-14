using CourierTracking.Domain;
using CourierTracking.UnitTests.Shipments;

namespace CourierTracking.UnitTests.Billing;

public sealed class PricingTests
{
    private static RateCard Card(decimal min = 0m) => RateCard.Create(ServiceType.Express, PricingZone.National, 0.5m, 80m, 0.5m, 40m, min, true, "admin");

    [Theory]
    [InlineData(0.2, 80)]     // inside the base weight
    [InlineData(0.5, 80)]
    [InlineData(0.51, 120)]   // a started step counts as a whole step
    [InlineData(1.0, 120)]
    [InlineData(2.3, 240)]    // 1.8 kg extra = 4 steps
    public void Freight_uses_the_base_slab_then_whole_additional_steps(decimal kg, decimal expected) =>
        Assert.Equal(expected, Card().FreightFor(kg));

    [Fact]
    public void Freight_is_never_below_the_minimum_charge() => Assert.Equal(150m, Card(min: 150m).FreightFor(0.3m));

    [Theory]
    [InlineData(0, 80, 0.5, 40, 0)]
    [InlineData(0.5, -1, 0.5, 40, 0)]
    [InlineData(0.5, 80.123, 0.5, 40, 0)]
    [InlineData(0.5, 80, 0, 40, 0)]
    public void Rate_cards_reject_invalid_values(decimal baseKg, decimal basePrice, decimal stepKg, decimal stepPrice, decimal min) =>
        Assert.Throws<DomainValidationException>(() => RateCard.Create(ServiceType.Standard, PricingZone.Local, baseKg, basePrice, stepKg, stepPrice, min, true, null));

    [Fact]
    public void Zone_is_local_for_the_same_city_within_state_for_the_same_state_otherwise_national()
    {
        Guid c1 = Guid.NewGuid(), c2 = Guid.NewGuid(), haryana = Guid.NewGuid(), rajasthan = Guid.NewGuid();
        Assert.Equal(PricingZone.Local, PricingZones.Resolve(c1, c1, haryana, haryana, "Gurugram", "Gurugram"));
        Assert.Equal(PricingZone.WithinState, PricingZones.Resolve(c1, c2, haryana, haryana, "Gurugram", "Faridabad"));
        Assert.Equal(PricingZone.National, PricingZones.Resolve(c1, c2, haryana, rajasthan, "Gurugram", "Jaipur"));
        // Older bookings without city ids fall back to the city name; unknown states are priced as national.
        Assert.Equal(PricingZone.Local, PricingZones.Resolve(null, null, null, null, "Churu, Rajasthan, India", "churu, rajasthan, india"));
        Assert.Equal(PricingZone.National, PricingZones.Resolve(null, null, null, null, "Churu", "Jaipur"));
    }

    [Fact]
    public void Charges_add_fuel_cod_fee_and_split_tax_inside_the_sellers_state()
    {
        var b = ChargeCalculator.Calculate(new ChargeInput(Freight: 200m, FuelSurchargePercent: 12.5m, PaymentMode.CashOnDelivery, CodAmount: 1000m,
            CodFeePercent: 2m, CodMinimumFee: 50m, AdditionalCharges: 30m, Discount: 5m, TaxRatePercent: 18m, IntraState: true));
        Assert.Equal(25m, b.FuelSurcharge);
        Assert.Equal(50m, b.CodFee);                      // 2% of 1000 = 20, below the 50 minimum
        Assert.Equal(300m, b.Taxable);                    // 200 + 25 + 50 + 30 - 5
        Assert.Equal(27m, b.Cgst);
        Assert.Equal(27m, b.Sgst);
        Assert.Equal(0m, b.Igst);
        Assert.Equal(354m, b.Total);
    }

    [Fact]
    public void Inter_state_tax_is_one_amount_and_rounding_is_half_away_from_zero()
    {
        var b = ChargeCalculator.Calculate(new ChargeInput(100.05m, 0m, PaymentMode.Prepaid, 0m, 2m, 50m, 0m, 0m, 18m, false));
        Assert.Equal(0m, b.CodFee);                       // not cash on delivery
        Assert.Equal(18.01m, b.Igst);                     // 18.009 rounds to 18.01
        Assert.Equal(118.06m, b.Total);
    }

    [Fact]
    public void A_discount_larger_than_the_charges_is_refused() =>
        Assert.Throws<BusinessRuleException>(() => ChargeCalculator.Calculate(new ChargeInput(100m, 0m, PaymentMode.Prepaid, 0m, 0m, 0m, 0m, 101m, 18m, false)));

    [Fact]
    public void Settings_require_a_state_and_valid_gstin_to_split_tax()
    {
        var s = BillingSettings.CreateDefault();
        Assert.Throws<DomainValidationException>(() => s.Update(10, 2, 50, "GST", 18, true, "Courier Co", null, null, null, null, 15, null, "a"));
        Assert.Throws<DomainValidationException>(() => s.Update(10, 2, 50, "GST", 18, true, "Courier Co", "NOT-A-GSTIN", null, Guid.NewGuid(), "Haryana", 15, null, "a"));
        Assert.Throws<DomainValidationException>(() => s.Update(101, 2, 50, "GST", 18, false, "Courier Co", null, null, null, null, 15, null, "a"));
        var haryana = Guid.NewGuid();
        s.Update(10, 2, 50, "GST", 18, true, "Courier Co", "06abcde1234f1z5", null, haryana, "Haryana", 15, null, "a");
        Assert.Equal("06ABCDE1234F1Z5", s.SellerTaxId);
        Assert.True(s.IsIntraState(haryana));
        Assert.False(s.IsIntraState(Guid.NewGuid()));
        Assert.False(s.IsIntraState(null));
    }

    [Fact]
    public void A_new_database_has_no_tax_rate_until_someone_sets_one()
    {
        var s = BillingSettings.CreateDefault();
        Assert.Equal(0m, s.TaxRatePercent);
        Assert.Equal(0m, s.FuelSurchargePercent);
    }
}

public sealed class ShipmentChargeAndInvoiceTests
{
    private static BillingSettings Settings(bool split = false)
    {
        var s = BillingSettings.CreateDefault();
        s.Update(10m, 2m, 40m, "GST", 18m, split, "Courier Co", split ? "06ABCDE1234F1Z5" : null, "1 Hub Road", split ? Guid.NewGuid() : null, "Haryana", 15, null, "admin");
        return s;
    }

    private static (Shipment Shipment, ShipmentCharge Charge) Priced(PaymentMode mode = PaymentMode.Prepaid, decimal cod = 0m)
    {
        var shipment = Shipment.Book("CRX2026000301", TestData.Input(mode, cod), Guid.NewGuid(), "user-1");
        var charge = ShipmentCharge.Create(shipment.Id);
        var card = RateCard.Create(ServiceType.Express, PricingZone.National, 0.5m, 80m, 0.5m, 40m, 0m, true, null);
        charge.Reprice(PricingZone.National, ServiceType.Express, 2m, card, Settings(), mode, cod, intraState: false);
        return (shipment, charge);
    }

    [Fact]
    public void Repricing_keeps_manual_adjustments()
    {
        var (_, c) = Priced();
        Assert.Equal(200m, c.Freight);                   // 80 + 3 × 40
        c.Adjust(50m, "Packing material", 20m, "Loyal sender", intraState: false, "manager");
        Assert.Equal(250m, c.TaxableAmount);             // 200 + 20 fuel + 50 - 20
        Assert.Equal(295m, c.Total);
        var card = RateCard.Create(ServiceType.Express, PricingZone.National, 0.5m, 80m, 0.5m, 40m, 0m, true, null);
        c.Reprice(PricingZone.National, ServiceType.Express, 1m, card, Settings(), PaymentMode.Prepaid, 0m, false);
        Assert.Equal(120m, c.Freight);
        Assert.Equal(50m, c.AdditionalCharges);
        Assert.Equal(20m, c.Discount);
        Assert.Equal(162m, c.TaxableAmount);             // 120 + 12 + 50 - 20
    }

    [Fact]
    public void Adjustments_need_reasons()
    {
        var (_, c) = Priced();
        Assert.Throws<DomainValidationException>(() => c.Adjust(10m, null, 0m, null, false, "m"));
        Assert.Throws<DomainValidationException>(() => c.Adjust(0m, null, 10m, " ", false, "m"));
    }

    [Fact]
    public void Invoicing_locks_the_charges_and_recomputes_tax_for_the_place_of_supply()
    {
        var line = Priced(PaymentMode.CashOnDelivery, 3000m);
        Assert.Equal(60m, line.Charge.CodFee);           // 2% of 3000
        var invoice = Invoice.Issue("INV-2026-000001", Guid.NewGuid(), new DateOnly(2026, 12, 12), BillToParty.Sender,
            BillingParty.Create("Asha Rao", "Rao Textiles", "12 MG Road", null, null, null, "Haryana"), intraState: true, Settings(), [line], null, "staff");
        Assert.Equal("Courier Co", invoice.SellerName);
        Assert.Equal("GST", invoice.TaxName);
        Assert.True(line.Charge.Locked);
        Assert.Equal(invoice.Id, line.Charge.InvoiceId);
        Assert.Equal(0m, invoice.Igst);
        Assert.Equal(invoice.Cgst, invoice.Sgst);
        Assert.Equal(new DateOnly(2026, 12, 27), invoice.DueDate);
        Assert.Equal(invoice.Total, invoice.Balance);
        Assert.Throws<BusinessRuleException>(() => line.Charge.Adjust(1m, "x", 0m, null, true, "m"));
    }

    [Fact]
    public void Cancelled_shipments_cannot_be_invoiced()
    {
        var line = Priced();
        line.Shipment.Cancel("Sender cancelled", "Gurugram", ShipmentLifecycle.CancellableByTransition);
        Assert.Throws<BusinessRuleException>(() => Issue(line));
    }

    [Fact]
    public void Payments_refunds_and_adjustments_drive_the_status_and_balance()
    {
        var invoice = Issue(Priced());
        var total = invoice.Total;                       // 236 = (200 + 20) × 1.18 … rounded per line
        invoice.Record(PaymentKind.Payment, PaymentMethod.Upi, 100m, "UPI-1", new DateOnly(2026, 12, 12), null, Guid.NewGuid(), "staff");
        Assert.Equal(InvoiceStatus.PartiallyPaid, invoice.Status);
        Assert.Throws<BusinessRuleException>(() => invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, total, null, new DateOnly(2026, 12, 12), null, Guid.NewGuid(), "staff"));
        invoice.Record(PaymentKind.Adjustment, null, 10m, null, new DateOnly(2026, 12, 12), "Late pickup goodwill", Guid.NewGuid(), "manager");
        invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, total - 110m, null, new DateOnly(2026, 12, 12), null, Guid.NewGuid(), "staff");
        Assert.Equal(InvoiceStatus.Paid, invoice.Status);
        Assert.Equal(0m, invoice.Balance);
        Assert.Throws<BusinessRuleException>(() => invoice.Record(PaymentKind.Refund, PaymentMethod.Cash, total, null, new DateOnly(2026, 12, 12), "too much", Guid.NewGuid(), "manager"));
        invoice.Record(PaymentKind.Refund, PaymentMethod.Cash, 26m, null, new DateOnly(2026, 12, 13), "Overcharged weight", Guid.NewGuid(), "manager");
        Assert.Equal(InvoiceStatus.PartiallyPaid, invoice.Status);
        Assert.Equal(26m, invoice.Balance);
    }

    [Fact]
    public void Refunds_and_adjustments_need_reasons_and_payments_need_a_method()
    {
        var invoice = Issue(Priced());
        var day = new DateOnly(2026, 12, 12);
        Assert.Throws<DomainValidationException>(() => invoice.Record(PaymentKind.Payment, null, 10m, null, day, null, Guid.NewGuid(), "s"));
        Assert.Throws<DomainValidationException>(() => invoice.Record(PaymentKind.Adjustment, null, 10m, null, day, null, Guid.NewGuid(), "s"));
        Assert.Throws<DomainValidationException>(() => invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, 10.001m, null, day, null, Guid.NewGuid(), "s"));
        Assert.Throws<DomainValidationException>(() => invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, 0m, null, day, null, Guid.NewGuid(), "s"));
    }

    [Fact]
    public void An_invoice_holding_money_cannot_be_voided_until_it_is_refunded()
    {
        var line = Priced();
        var invoice = Issue(line);
        var day = new DateOnly(2026, 12, 12);
        invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, 50m, null, day, null, Guid.NewGuid(), "s");
        Assert.Throws<BusinessRuleException>(() => invoice.Void("Wrong party", "manager"));
        invoice.Record(PaymentKind.Refund, PaymentMethod.Cash, 50m, null, day, "Re-issuing to receiver", Guid.NewGuid(), "manager");
        invoice.Void("Wrong party", "manager");
        Assert.Equal(InvoiceStatus.Void, invoice.Status);
        Assert.All(invoice.Items, i => Assert.False(i.IsActive));
        Assert.Throws<BusinessRuleException>(() => invoice.Record(PaymentKind.Payment, PaymentMethod.Cash, 1m, null, day, null, Guid.NewGuid(), "s"));
    }

    private static Invoice Issue((Shipment, ShipmentCharge) line) =>
        Invoice.Issue("INV-2026-000002", Guid.NewGuid(), new DateOnly(2026, 12, 12), BillToParty.Sender,
            BillingParty.Create("Asha Rao", null, null, null, null, null, null), false, Settings(), [line], null, "staff");
}

public sealed class CodCollectionTests
{
    [Fact]
    public void Cash_moves_from_agent_to_branch_to_sender_in_order()
    {
        var c = CodCollection.Collect(Guid.NewGuid(), 2500m, DateTime.UtcNow, "agent", Guid.NewGuid());
        Assert.Throws<BusinessRuleException>(() => c.Remit("NEFT-1", "admin"));
        c.Deposit("manager");
        Assert.Throws<BusinessRuleException>(() => c.Deposit("manager"));
        Assert.Throws<DomainValidationException>(() => c.Remit(" ", "admin"));
        c.Remit("NEFT-1", "admin");
        Assert.Equal(CodStatus.Remitted, c.Status);
        Assert.Throws<BusinessRuleException>(() => c.Remit("NEFT-2", "admin"));
    }
}
