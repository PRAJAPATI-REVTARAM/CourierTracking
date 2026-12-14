using System.Text.RegularExpressions;

namespace CourierTracking.Domain;

public enum CustomerType { Individual, Business }

/// <summary>Active customers can book. On hold blocks new bookings until released; closed accounts are kept for history only.</summary>
public enum CustomerStatus { Active, OnHold, Closed }

public enum CustomerActivityKind { Created, ProfileUpdated, AddressAdded, AddressUpdated, AddressRemoved, CreditTermsChanged, PricingChanged, StatusChanged, Note }

/// <summary>What staff enter for a customer's profile. Created through <see cref="Create"/>, which validates and normalises it.</summary>
public sealed partial record CustomerProfile
{
    public const int MaxNameLength = 160;
    public const int MaxContactLength = 120;
    public const int MaxEmailLength = 254;
    public const int MaxNotesLength = 1000;

    public CustomerType Type { get; init; }
    public string Name { get; init; } = "";
    public string? ContactPerson { get; init; }
    public string Mobile { get; init; } = "";
    public string? Email { get; init; }
    public string? TaxId { get; init; }
    public string? Notes { get; init; }

    public static CustomerProfile Create(CustomerType type, string? name, string? contactPerson, string? mobile, string? email, string? taxId, string? notes)
    {
        var n = Text(name, MaxNameLength, type == CustomerType.Business ? "business name" : "customer name", required: true)!;
        var m = Mobiles.Normalise(mobile) ?? throw new DomainValidationException("Enter a valid mobile number (10 to 15 digits, optional +).");
        var e = Text(email, MaxEmailLength, "email");
        if (e is not null && !EmailPattern().IsMatch(e)) throw new DomainValidationException("Enter a valid email address.");
        var tax = Text(taxId, 15, "GSTIN")?.ToUpperInvariant();
        if (tax is not null && !BillingSettings.IsValidGstin(tax)) throw new DomainValidationException("The GSTIN is not valid (15 characters, for example 06ABCDE1234F1Z5).");
        return new CustomerProfile
        {
            Type = type,
            Name = n,
            // A contact person is the individual to speak to at a business; an individual is their own contact.
            ContactPerson = type == CustomerType.Business ? Text(contactPerson, MaxContactLength, "contact person") : null,
            Mobile = m,
            Email = e,
            TaxId = tax,
            Notes = Text(notes, MaxNotesLength, "notes"),
        };
    }

    internal static string? Text(string? value, int max, string field, bool required = false)
    {
        if (string.IsNullOrWhiteSpace(value))
            return required ? throw new DomainValidationException($"Enter the {field}.") : null;
        var v = value.Trim();
        if (v.Length > max) throw new DomainValidationException($"The {field} cannot be longer than {max} characters.");
        return v;
    }

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]+$")]
    private static partial Regex EmailPattern();
}

/// <summary>Mobile numbers are stored as digits with an optional leading +, so duplicates are found however they were typed.</summary>
public static class Mobiles
{
    public static string? Normalise(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Any(c => !(char.IsDigit(c) || c is ' ' or '-' or '+' or '(' or ')'))) return null;
        if (v.LastIndexOf('+') > 0) return null;
        var digits = new string(v.Where(char.IsDigit).ToArray());
        if (digits.Length is < 10 or > 15) return null;
        return v.StartsWith('+') ? "+" + digits : digits;
    }
}

/// <summary>
/// A customer account: an individual or a business that books shipments and is invoiced for them. Bookings and invoices link to
/// the account; the sender and bill-to details on them are still copied, so history never changes when a profile is edited.
/// </summary>
public sealed class Customer
{
    public const int MaxAddresses = 20;
    public const decimal MaxCreditLimit = 100_000_000m;
    public const decimal MaxDiscountPercent = 50m;
    public const int MaxPaymentTermsDays = 180;
    public const int MaxReasonLength = 300;

    private Customer() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string Code { get; private set; } = "";
    public CustomerType Type { get; private set; }
    public string Name { get; private set; } = "";
    public string? ContactPerson { get; private set; }
    public string Mobile { get; private set; } = "";
    public string? Email { get; private set; }
    public string? TaxId { get; private set; }
    public string? Notes { get; private set; }
    /// <summary>The branch that manages the account; null means the account is company-wide.</summary>
    public Guid? HomeBranchId { get; private set; }
    public CustomerStatus Status { get; private set; } = CustomerStatus.Active;
    public string? StatusReason { get; private set; }
    /// <summary>Credit allowed on account. Zero means the customer pays as they book (no credit check).</summary>
    public decimal CreditLimit { get; private set; }
    /// <summary>Days to pay an invoice; null uses the company's standard terms.</summary>
    public int? PaymentTermsDays { get; private set; }
    /// <summary>Percent off the standard freight when no contract rate applies.</summary>
    public decimal FreightDiscountPercent { get; private set; }
    public DateTime CreatedUtc { get; private set; } = DateTime.UtcNow;
    public string? CreatedByUserId { get; private set; }
    public DateTime UpdatedUtc { get; private set; } = DateTime.UtcNow;
    public byte[] RowVersion { get; private set; } = [];

    public ICollection<CustomerAddress> Addresses { get; private set; } = new List<CustomerAddress>();
    public ICollection<CustomerRate> Rates { get; private set; } = new List<CustomerRate>();

    public bool OnCredit => CreditLimit > 0;

    public static Customer Create(string code, CustomerProfile profile, Guid? homeBranchId, string? userId)
    {
        if (string.IsNullOrWhiteSpace(code)) throw new ArgumentException("A customer code is required.", nameof(code));
        var c = new Customer { Code = code, HomeBranchId = homeBranchId, CreatedByUserId = userId };
        c.Apply(profile);
        return c;
    }

    public void UpdateProfile(CustomerProfile profile)
    {
        Apply(profile);
        Touch();
    }

    public void MoveToBranch(Guid? homeBranchId)
    {
        HomeBranchId = homeBranchId;
        Touch();
    }

    public void SetCreditTerms(decimal creditLimit, int? paymentTermsDays, decimal freightDiscountPercent)
    {
        Money.Entered(creditLimit, "Credit limit");
        if (creditLimit > MaxCreditLimit) throw new DomainValidationException("The credit limit is too large.");
        if (paymentTermsDays is < 0 or > MaxPaymentTermsDays) throw new DomainValidationException($"Payment terms must be between 0 and {MaxPaymentTermsDays} days.");
        if (freightDiscountPercent < 0 || freightDiscountPercent > MaxDiscountPercent)
            throw new DomainValidationException($"The freight discount must be between 0 and {MaxDiscountPercent}%.");
        if (freightDiscountPercent != Math.Round(freightDiscountPercent, 2)) throw new DomainValidationException("The freight discount can have at most 2 decimal places.");
        CreditLimit = Money.Round(creditLimit);
        PaymentTermsDays = paymentTermsDays;
        FreightDiscountPercent = freightDiscountPercent;
        Touch();
    }

    /// <summary>Puts the account on hold, closes it or makes it active again. Hold and close need a reason.</summary>
    public void SetStatus(CustomerStatus status, string? reason)
    {
        var r = CustomerProfile.Text(reason, MaxReasonLength, "reason");
        if (status != CustomerStatus.Active && r is null) throw new DomainValidationException("Enter a reason.");
        Status = status;
        StatusReason = status == CustomerStatus.Active ? null : r;
        Touch();
    }

    /// <summary>New bookings and invoices need an active account.</summary>
    public void EnsureCanBook()
    {
        if (Status == CustomerStatus.OnHold) throw new BusinessRuleException($"{Name} ({Code}) is on hold: {StatusReason}. Release the hold before booking for this customer.");
        if (Status == CustomerStatus.Closed) throw new BusinessRuleException($"{Name} ({Code}) is closed and cannot be used for new bookings.");
    }

    /// <summary>The invoice due date under this customer's terms, or the company's when the customer has none.</summary>
    public DateOnly DueDate(DateOnly issueDate, int companyTermsDays) => issueDate.AddDays(PaymentTermsDays ?? companyTermsDays);

    public CustomerAddress AddAddress(AddressInput input)
    {
        if (Addresses.Count >= MaxAddresses) throw new BusinessRuleException($"A customer can have at most {MaxAddresses} addresses.");
        var makeDefault = input.IsDefault || Addresses.Count == 0;
        if (makeDefault) foreach (var a in Addresses) a.IsDefault = false;
        var address = new CustomerAddress(Id, input with { IsDefault = makeDefault });
        Addresses.Add(address);
        Touch();
        return address;
    }

    public CustomerAddress UpdateAddress(Guid addressId, AddressInput input)
    {
        var address = Addresses.SingleOrDefault(a => a.Id == addressId) ?? throw new KeyNotFoundException("Address not found.");
        // The default can be moved to another address but not simply switched off: one address is always the default.
        var makeDefault = input.IsDefault || address.IsDefault;
        if (makeDefault) foreach (var a in Addresses.Where(a => a.Id != addressId)) a.IsDefault = false;
        address.Apply(input with { IsDefault = makeDefault });
        Touch();
        return address;
    }

    /// <summary>Removes an address. If it was the default, the oldest remaining address becomes the default.</summary>
    public CustomerAddress RemoveAddress(Guid addressId)
    {
        var address = Addresses.SingleOrDefault(a => a.Id == addressId) ?? throw new KeyNotFoundException("Address not found.");
        Addresses.Remove(address);
        if (address.IsDefault && Addresses.OrderBy(a => a.CreatedUtc).FirstOrDefault() is { } next) next.IsDefault = true;
        Touch();
        return address;
    }

    public CustomerAddress? DefaultAddress => Addresses.FirstOrDefault(a => a.IsDefault) ?? Addresses.OrderBy(a => a.CreatedUtc).FirstOrDefault();

    /// <summary>Adds or replaces the contract rate for a service and zone.</summary>
    public CustomerRate SetRate(ServiceType service, PricingZone zone, decimal baseWeightKg, decimal basePrice, decimal stepKg, decimal stepPrice,
        decimal minimumCharge, bool isActive, string? userId)
    {
        var rate = Rates.SingleOrDefault(r => r.ServiceType == service && r.Zone == zone);
        if (rate is null) { rate = new CustomerRate(Id, service, zone); Rates.Add(rate); }
        rate.Update(baseWeightKg, basePrice, stepKg, stepPrice, minimumCharge, isActive, userId);
        Touch();
        return rate;
    }

    private void Apply(CustomerProfile p)
    {
        Type = p.Type; Name = p.Name; ContactPerson = p.ContactPerson; Mobile = p.Mobile; Email = p.Email; TaxId = p.TaxId; Notes = p.Notes;
    }

    private void Touch() => UpdatedUtc = DateTime.UtcNow;
}

/// <summary>An address as entered. The city comes from the location masters; its name and state are copied for display.</summary>
public sealed record AddressInput(string? Label, string? ContactName, string? Mobile, string? AddressLine1, string? AddressLine2,
    Guid? CityId, string City, string? StateName, string? PostalCode, bool IsDefault);

/// <summary>A pickup or billing address of a customer. The default address prefills new bookings and invoices.</summary>
public sealed partial class CustomerAddress
{
    public const int MaxLabelLength = 40;

    private CustomerAddress() { }

    internal CustomerAddress(Guid customerId, AddressInput input)
    {
        CustomerId = customerId;
        Apply(input);
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CustomerId { get; private set; }
    public string Label { get; private set; } = "";
    public string? ContactName { get; private set; }
    public string? Mobile { get; private set; }
    public string AddressLine1 { get; private set; } = "";
    public string? AddressLine2 { get; private set; }
    public Guid? CityId { get; private set; }
    public string City { get; private set; } = "";
    public string? StateName { get; private set; }
    public string PostalCode { get; private set; } = "";
    public bool IsDefault { get; internal set; }
    public DateTime CreatedUtc { get; private set; } = DateTime.UtcNow;

    internal void Apply(AddressInput i)
    {
        Label = CustomerProfile.Text(i.Label, MaxLabelLength, "address label") ?? "Address";
        ContactName = CustomerProfile.Text(i.ContactName, CustomerProfile.MaxContactLength, "contact name");
        if (!string.IsNullOrWhiteSpace(i.Mobile))
            Mobile = Mobiles.Normalise(i.Mobile) ?? throw new DomainValidationException("Enter a valid mobile number for the address (10 to 15 digits).");
        else Mobile = null;
        AddressLine1 = CustomerProfile.Text(i.AddressLine1, 200, "address line 1", required: true)!;
        AddressLine2 = CustomerProfile.Text(i.AddressLine2, 200, "address line 2");
        City = CustomerProfile.Text(i.City, 120, "city", required: true)!;
        CityId = i.CityId;
        StateName = CustomerProfile.Text(i.StateName, 120, "state");
        var postal = CustomerProfile.Text(i.PostalCode, 12, "postal code", required: true)!;
        if (!PostalPattern().IsMatch(postal)) throw new DomainValidationException("Enter a valid postal code.");
        PostalCode = postal;
        IsDefault = i.IsDefault;
    }

    /// <summary>The address on one line, as printed on invoices.</summary>
    public string OneLine() => string.Join(", ", new[] { AddressLine1, AddressLine2, City, PostalCode }.Where(x => !string.IsNullOrWhiteSpace(x)));

    [GeneratedRegex(@"^[A-Za-z0-9][A-Za-z0-9 \-]{2,11}$")]
    private static partial Regex PostalPattern();
}

/// <summary>
/// A contract rate agreed with one customer for a service and zone, in the same weight-slab form as the standard rate cards.
/// When active, it replaces the standard card for that customer's bookings; the customer's freight discount does not apply on top.
/// </summary>
public sealed class CustomerRate
{
    private CustomerRate() { }

    internal CustomerRate(Guid customerId, ServiceType service, PricingZone zone)
    {
        CustomerId = customerId; ServiceType = service; Zone = zone;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CustomerId { get; private set; }
    public ServiceType ServiceType { get; private set; }
    public PricingZone Zone { get; private set; }
    public decimal BaseWeightKg { get; private set; }
    public decimal BasePrice { get; private set; }
    public decimal AdditionalWeightStepKg { get; private set; }
    public decimal AdditionalStepPrice { get; private set; }
    public decimal MinimumCharge { get; private set; }
    public bool IsActive { get; private set; } = true;
    public DateTime UpdatedUtc { get; private set; } = DateTime.UtcNow;
    public string? UpdatedByUserId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    internal void Update(decimal baseWeightKg, decimal basePrice, decimal stepKg, decimal stepPrice, decimal minimumCharge, bool isActive, string? userId)
    {
        BaseWeightKg = RateCard.ValidWeight(baseWeightKg, "Base weight");
        AdditionalWeightStepKg = RateCard.ValidWeight(stepKg, "Additional weight step");
        BasePrice = Money.Entered(basePrice, "Base price");
        AdditionalStepPrice = Money.Entered(stepPrice, "Price per additional step");
        MinimumCharge = Money.Entered(minimumCharge, "Minimum charge");
        IsActive = isActive;
        UpdatedUtc = DateTime.UtcNow;
        UpdatedByUserId = userId;
    }

    public decimal FreightFor(decimal chargeableWeightKg) =>
        RateCard.SlabFreight(BaseWeightKg, BasePrice, AdditionalWeightStepKg, AdditionalStepPrice, MinimumCharge, chargeableWeightKg);
}

/// <summary>One line in a customer's activity history: profile, credit and pricing changes, status changes and staff notes.</summary>
public sealed class CustomerActivity
{
    public const int MaxSummaryLength = 500;

    private CustomerActivity() { }

    public CustomerActivity(Guid customerId, CustomerActivityKind kind, string summary, string? userId)
    {
        CustomerId = customerId;
        Kind = kind;
        Summary = CustomerProfile.Text(summary, MaxSummaryLength, kind == CustomerActivityKind.Note ? "note" : "summary", required: true)!;
        UserId = userId;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid CustomerId { get; private set; }
    public DateTime OccurredUtc { get; private set; } = DateTime.UtcNow;
    public CustomerActivityKind Kind { get; private set; }
    public string Summary { get; private set; } = "";
    public string? UserId { get; private set; }
}

/// <summary>How a shipment's freight was arrived at.</summary>
public sealed record FreightQuote(decimal Freight, Guid? RateCardId, Guid? CustomerRateId, decimal DiscountPercent)
{
    public string Basis => CustomerRateId is not null ? "Customer contract rate"
        : DiscountPercent > 0 ? $"Standard rate less {DiscountPercent:0.##}% customer discount"
        : "Standard rate";
}

/// <summary>
/// Customer-specific pricing: an active contract rate for the service and zone wins; otherwise the standard rate card, less
/// the customer's freight discount. Fuel surcharge, COD fee and tax are then applied as for everyone.
/// </summary>
public static class CustomerPricing
{
    public static FreightQuote? Freight(RateCard? standard, CustomerRate? contract, decimal discountPercent, decimal chargeableKg)
    {
        if (contract is { IsActive: true })
            return new FreightQuote(contract.FreightFor(chargeableKg), null, contract.Id, 0m);
        if (standard is null) return null;
        var freight = standard.FreightFor(chargeableKg);
        if (discountPercent <= 0) return new FreightQuote(freight, standard.Id, null, 0m);
        return new FreightQuote(Money.Round(freight * (100m - discountPercent) / 100m), standard.Id, null, discountPercent);
    }
}

/// <summary>
/// Credit control. Exposure is what the customer owes on invoices plus priced bookings not yet invoiced. A booking that would
/// take exposure above the limit is refused; customers with no limit pay as they book and are not checked.
/// </summary>
public static class CustomerCredit
{
    public sealed record Position(decimal Limit, decimal Outstanding, decimal Uninvoiced)
    {
        public decimal Exposure => Outstanding + Uninvoiced;
        public decimal? Available => Limit > 0 ? Limit - Exposure : null;
    }

    public static void EnsureWithinLimit(Customer customer, Position position, decimal newAmount)
    {
        if (!customer.OnCredit || newAmount <= 0) return;
        var after = position.Exposure + newAmount;
        if (after > customer.CreditLimit)
            throw new BusinessRuleException(
                $"This booking would take {customer.Name} ({customer.Code}) over their credit limit of {Format(customer.CreditLimit)}: " +
                $"they owe {Format(position.Exposure)} and this booking adds {Format(newAmount)}. Record a payment, raise the limit or book it as To pay.");
    }

    private static string Format(decimal amount) => "₹" + amount.ToString("#,##0.00", System.Globalization.CultureInfo.GetCultureInfo("en-IN"));
}
