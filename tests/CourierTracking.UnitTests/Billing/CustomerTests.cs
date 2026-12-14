using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Billing;

/// <summary>Phase 11 customer rules: profiles, addresses, status, credit terms, customer pricing and the credit check.</summary>
public sealed class CustomerTests
{
    private static CustomerProfile Business(string? gstin = null, string mobile = "+91 98100 12345") =>
        CustomerProfile.Create(CustomerType.Business, "  Mehta Exports  ", " Rohan Mehta ", mobile, "Accounts@Mehta.example", gstin, null);

    private static Customer Account(decimal creditLimit = 0m, int? terms = null, decimal discount = 0m)
    {
        var c = Customer.Create("CUS-000001", Business(), null, "admin");
        c.SetCreditTerms(creditLimit, terms, discount);
        return c;
    }

    private static AddressInput Address(string label = "Office", bool isDefault = false) =>
        new(label, null, null, "12 MG Road", null, Guid.NewGuid(), "Gurugram", "Haryana", "122001", isDefault);

    // ------------------------------------------------------------ profile

    [Fact]
    public void Profiles_are_trimmed_and_normalised()
    {
        var p = Business(gstin: "06aaacm1234k1z2");
        Assert.Equal(("Mehta Exports", "Rohan Mehta", "+919810012345", "06AAACM1234K1Z2"), (p.Name, p.ContactPerson, p.Mobile, p.TaxId));
        Assert.Equal("Accounts@Mehta.example", p.Email); // kept as entered: the part before @ may be case-sensitive
    }

    [Fact]
    public void Individuals_have_no_contact_person() =>
        Assert.Null(CustomerProfile.Create(CustomerType.Individual, "Neha Gupta", "Someone", "9810012345", null, null, null).ContactPerson);

    [Theory]
    [InlineData("", "9810012345", null, null)]                 // name required
    [InlineData("Mehta", "12345", null, null)]                 // too few digits
    [InlineData("Mehta", "98100 12345 x", null, null)]         // letters
    [InlineData("Mehta", "98+10012345", null, null)]           // + not at the start
    [InlineData("Mehta", "9810012345", "not-an-email", null)]
    [InlineData("Mehta", "9810012345", null, "06AAACM1234K1Z")] // GSTIN one character short
    public void Invalid_profiles_are_refused(string name, string mobile, string? email, string? gstin) =>
        Assert.Throws<DomainValidationException>(() => CustomerProfile.Create(CustomerType.Business, name, null, mobile, email, gstin, null));

    [Fact]
    public void Long_names_are_refused() =>
        Assert.Throws<DomainValidationException>(() => CustomerProfile.Create(CustomerType.Business, new string('A', 161), null, "9810012345", null, null, null));

    // ------------------------------------------------------------ addresses

    [Fact]
    public void The_first_address_is_the_default_and_one_address_always_is()
    {
        var c = Account();
        var first = c.AddAddress(Address("Office"));
        Assert.True(first.IsDefault);
        var second = c.AddAddress(Address("Warehouse", isDefault: true));
        Assert.True(second.IsDefault);
        Assert.False(first.IsDefault);

        // Switching the default off on the default address keeps it the default.
        c.UpdateAddress(second.Id, Address("Warehouse", isDefault: false));
        Assert.True(second.IsDefault);

        c.RemoveAddress(second.Id);
        Assert.True(first.IsDefault);
        Assert.Same(first, c.DefaultAddress);
    }

    [Fact]
    public void Addresses_need_a_valid_postal_code_and_are_limited()
    {
        var c = Account();
        Assert.Throws<DomainValidationException>(() => c.AddAddress(Address() with { PostalCode = "#1" }));
        Assert.Throws<DomainValidationException>(() => c.AddAddress(Address() with { AddressLine1 = " " }));
        for (var i = 0; i < Customer.MaxAddresses; i++) c.AddAddress(Address("A" + i));
        Assert.Throws<BusinessRuleException>(() => c.AddAddress(Address("One too many")));
        Assert.Equal("12 MG Road, Gurugram, 122001", c.DefaultAddress!.OneLine());
    }

    // ------------------------------------------------------------ status and terms

    [Fact]
    public void Holds_and_closures_need_a_reason_and_stop_bookings()
    {
        var c = Account();
        Assert.Throws<DomainValidationException>(() => c.SetStatus(CustomerStatus.OnHold, " "));
        c.SetStatus(CustomerStatus.OnHold, "Cheque bounced");
        Assert.Contains("Cheque bounced", Assert.Throws<BusinessRuleException>(c.EnsureCanBook).Message);
        c.SetStatus(CustomerStatus.Active, "ignored");
        Assert.Null(c.StatusReason);
        c.EnsureCanBook();
        c.SetStatus(CustomerStatus.Closed, "Business closed");
        Assert.Contains("closed", Assert.Throws<BusinessRuleException>(c.EnsureCanBook).Message);
    }

    [Theory]
    [InlineData(-1, null, 0)]
    [InlineData(1_000_000_000, null, 0)]
    [InlineData(1000, 181, 0)]
    [InlineData(1000, -1, 0)]
    [InlineData(1000, 30, 50.01)]
    [InlineData(1000, 30, 12.345)]
    public void Credit_terms_are_bounded(decimal limit, int? days, decimal discount) =>
        Assert.Throws<DomainValidationException>(() => Account().SetCreditTerms(limit, days, discount));

    [Fact]
    public void Due_dates_follow_the_customers_terms_or_the_companys()
    {
        var issued = new DateOnly(2026, 12, 13);
        Assert.Equal(new DateOnly(2027, 1, 12), Account(terms: 30).DueDate(issued, 15));
        Assert.Equal(new DateOnly(2026, 12, 28), Account().DueDate(issued, 15));
        Assert.Equal(issued, Account(terms: 0).DueDate(issued, 15));
    }

    // ------------------------------------------------------------ pricing

    private static RateCard Standard() => RateCard.Create(ServiceType.Express, PricingZone.National, 0.5m, 130m, 0.5m, 65m, 130m, true, "admin");

    [Fact]
    public void Without_a_contract_the_standard_card_applies_less_the_discount()
    {
        var plain = CustomerPricing.Freight(Standard(), null, 0m, 10m)!;
        Assert.Equal((1365m, "Standard rate"), (plain.Freight, plain.Basis));
        var discounted = CustomerPricing.Freight(Standard(), null, 7.5m, 10m)!;
        Assert.Equal(1262.63m, discounted.Freight); // 1365 × 0.925 = 1262.625, rounded half away from zero
        Assert.Equal("Standard rate less 7.5% customer discount", discounted.Basis);
        Assert.Null(CustomerPricing.Freight(null, null, 10m, 10m));
    }

    [Fact]
    public void An_active_contract_rate_replaces_the_card_and_the_discount()
    {
        var c = Account(discount: 10m);
        var rate = c.SetRate(ServiceType.Express, PricingZone.National, 0.5m, 100m, 0.5m, 50m, 100m, true, "admin");
        var q = CustomerPricing.Freight(Standard(), rate, c.FreightDiscountPercent, 10m)!;
        Assert.Equal((1050m, rate.Id, 0m, "Customer contract rate"), (q.Freight, q.CustomerRateId!.Value, q.DiscountPercent, q.Basis));

        // Setting the same service and zone again changes the rate instead of adding another; inactive rates are ignored.
        var again = c.SetRate(ServiceType.Express, PricingZone.National, 0.5m, 100m, 0.5m, 50m, 100m, false, "admin");
        Assert.Same(rate, again);
        Assert.Single(c.Rates);
        Assert.Equal(1228.50m, CustomerPricing.Freight(Standard(), again, c.FreightDiscountPercent, 10m)!.Freight);
    }

    [Fact]
    public void Contract_rates_are_validated_like_rate_cards() =>
        Assert.Throws<DomainValidationException>(() => Account().SetRate(ServiceType.Express, PricingZone.Local, 0m, 100m, 0.5m, 50m, 0m, true, "admin"));

    // ------------------------------------------------------------ credit

    [Fact]
    public void Bookings_within_the_limit_pass_and_over_it_are_refused()
    {
        var c = Account(creditLimit: 5000m);
        var position = new CustomerCredit.Position(5000m, 2500m, 1000m);
        Assert.Equal((3500m, 1500m), (position.Exposure, position.Available!.Value));
        CustomerCredit.EnsureWithinLimit(c, position, 1500m); // exactly at the limit
        var refused = Assert.Throws<BusinessRuleException>(() => CustomerCredit.EnsureWithinLimit(c, position, 1500.01m));
        Assert.Contains("₹5,000.00", refused.Message);
        Assert.Contains("₹3,500.00", refused.Message);
    }

    [Fact]
    public void Customers_without_a_limit_are_not_checked()
    {
        var c = Account();
        Assert.False(c.OnCredit);
        Assert.Null(new CustomerCredit.Position(0m, 1_000_000m, 0m).Available);
        CustomerCredit.EnsureWithinLimit(c, new CustomerCredit.Position(0m, 1_000_000m, 0m), 99_999m);
    }

    // ------------------------------------------------------------ links

    [Fact]
    public void Activity_notes_need_text()
    {
        Assert.Throws<DomainValidationException>(() => new CustomerActivity(Guid.NewGuid(), CustomerActivityKind.Note, "  ", "u1"));
        Assert.Throws<DomainValidationException>(() => new CustomerActivity(Guid.NewGuid(), CustomerActivityKind.Note, new string('x', 501), "u1"));
        Assert.Equal("Called about rates", new CustomerActivity(Guid.NewGuid(), CustomerActivityKind.Note, " Called about rates ", "u1").Summary);
    }
}
