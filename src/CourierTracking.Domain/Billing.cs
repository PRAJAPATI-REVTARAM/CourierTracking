using System.Text.RegularExpressions;

namespace CourierTracking.Domain;

/// <summary>Distance band used to pick a rate: same city, same state, or anywhere else in the country.</summary>
public enum PricingZone { Local, WithinState, National }

public static class PricingZones
{
    /// <summary>Same city (by master id, or by name for older bookings) is Local; same state is WithinState; otherwise National.</summary>
    public static PricingZone Resolve(Guid? originCityId, Guid? destinationCityId, Guid? originStateId, Guid? destinationStateId,
        string? originCity, string? destinationCity)
    {
        if (originCityId is not null && originCityId == destinationCityId) return PricingZone.Local;
        if (originCityId is null || destinationCityId is null)
        {
            if (!string.IsNullOrWhiteSpace(originCity) && string.Equals(originCity.Trim(), destinationCity?.Trim(), StringComparison.OrdinalIgnoreCase))
                return PricingZone.Local;
        }
        if (originStateId is not null && originStateId == destinationStateId) return PricingZone.WithinState;
        return PricingZone.National;
    }

    public static string Describe(PricingZone zone) => zone switch
    {
        PricingZone.Local => "Local (same city)",
        PricingZone.WithinState => "Within state",
        _ => "National",
    };
}

/// <summary>Money rounding used everywhere in billing: 2 decimal places, halves away from zero.</summary>
public static class Money
{
    public const decimal MaxAmount = 99_999_999m;

    public static decimal Round(decimal value) => Math.Round(value, 2, MidpointRounding.AwayFromZero);

    /// <summary>Validates an amount entered by a person: not negative, at most 2 decimal places, within range.</summary>
    public static decimal Entered(decimal value, string field, bool allowZero = true)
    {
        if (value < 0 || (!allowZero && value == 0)) throw new DomainValidationException($"{field} must be {(allowZero ? "zero or more" : "more than zero")}.");
        if (value > MaxAmount) throw new DomainValidationException($"{field} is too large.");
        if (value != Round(value)) throw new DomainValidationException($"{field} can have at most 2 decimal places.");
        return value;
    }

    internal static decimal Percent(decimal value, string field)
    {
        if (value < 0 || value > 100) throw new DomainValidationException($"{field} must be between 0 and 100.");
        if (value != Math.Round(value, 3)) throw new DomainValidationException($"{field} can have at most 3 decimal places.");
        return value;
    }
}

/// <summary>
/// Weight-slab price for one service in one zone: the base price covers the first <see cref="BaseWeightKg"/>, each further
/// started step of <see cref="AdditionalWeightStepKg"/> adds <see cref="AdditionalStepPrice"/>, and the result is never
/// below <see cref="MinimumCharge"/>.
/// </summary>
public sealed class RateCard
{
    private RateCard() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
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

    public static RateCard Create(ServiceType service, PricingZone zone, decimal baseWeightKg, decimal basePrice,
        decimal stepKg, decimal stepPrice, decimal minimumCharge, bool isActive, string? userId)
    {
        var card = new RateCard { ServiceType = service, Zone = zone };
        card.Update(baseWeightKg, basePrice, stepKg, stepPrice, minimumCharge, isActive, userId);
        return card;
    }

    public void Update(decimal baseWeightKg, decimal basePrice, decimal stepKg, decimal stepPrice, decimal minimumCharge, bool isActive, string? userId)
    {
        BaseWeightKg = Weight(baseWeightKg, "Base weight");
        AdditionalWeightStepKg = Weight(stepKg, "Additional weight step");
        BasePrice = Money.Entered(basePrice, "Base price");
        AdditionalStepPrice = Money.Entered(stepPrice, "Price per additional step");
        MinimumCharge = Money.Entered(minimumCharge, "Minimum charge");
        IsActive = isActive;
        UpdatedUtc = DateTime.UtcNow;
        UpdatedByUserId = userId;
    }

    /// <summary>Freight for a chargeable weight (kg). Partial steps count as whole steps.</summary>
    public decimal FreightFor(decimal chargeableWeightKg) =>
        SlabFreight(BaseWeightKg, BasePrice, AdditionalWeightStepKg, AdditionalStepPrice, MinimumCharge, chargeableWeightKg);

    /// <summary>The weight-slab arithmetic shared by standard rate cards and customer contract rates.</summary>
    internal static decimal SlabFreight(decimal baseKg, decimal basePrice, decimal stepKg, decimal stepPrice, decimal minimum, decimal chargeableWeightKg)
    {
        if (chargeableWeightKg < 0) throw new DomainValidationException("Weight cannot be negative.");
        var extra = Math.Max(0m, chargeableWeightKg - baseKg);
        var steps = Math.Ceiling(extra / stepKg);
        return Money.Round(Math.Max(basePrice + steps * stepPrice, minimum));
    }

    internal static decimal ValidWeight(decimal value, string field) => Weight(value, field);

    private static decimal Weight(decimal value, string field)
    {
        if (value <= 0 || value > 1000) throw new DomainValidationException($"{field} must be more than 0 and at most 1000 kg.");
        if (value != Math.Round(value, 3)) throw new DomainValidationException($"{field} can have at most 3 decimal places.");
        return value;
    }
}

/// <summary>
/// Company-wide billing configuration (a single row). Rates are configuration, never constants in code: a new database
/// starts with every percentage at zero, and pricing reports that tax is not configured until an administrator sets it.
/// </summary>
public sealed partial class BillingSettings
{
    public const int SingletonId = 1;
    public const int MaxTextLength = 300;

    private BillingSettings() { }

    public int Id { get; private set; } = SingletonId;
    public decimal FuelSurchargePercent { get; private set; }
    public decimal CodFeePercent { get; private set; }
    public decimal CodMinimumFee { get; private set; }
    /// <summary>Label printed on invoices, e.g. "GST".</summary>
    public string TaxName { get; private set; } = "Tax";
    public decimal TaxRatePercent { get; private set; }
    /// <summary>When true, tax within the seller's state is split into two equal halves (for example CGST and SGST).</summary>
    public bool SplitIntraStateTax { get; private set; }
    public string SellerName { get; private set; } = "";
    public string? SellerTaxId { get; private set; }
    public string? SellerAddress { get; private set; }
    public Guid? SellerStateId { get; private set; }
    public string? SellerStateName { get; private set; }
    public int PaymentTermsDays { get; private set; }
    public string? InvoiceFooter { get; private set; }
    public DateTime UpdatedUtc { get; private set; } = DateTime.UtcNow;
    public string? UpdatedByUserId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public static BillingSettings CreateDefault() => new();

    public void Update(decimal fuelPercent, decimal codPercent, decimal codMinimum, string taxName, decimal taxRatePercent, bool splitIntraState,
        string sellerName, string? sellerTaxId, string? sellerAddress, Guid? sellerStateId, string? sellerStateName, int paymentTermsDays,
        string? invoiceFooter, string? userId)
    {
        FuelSurchargePercent = Money.Percent(fuelPercent, "Fuel surcharge");
        CodFeePercent = Money.Percent(codPercent, "COD fee");
        CodMinimumFee = Money.Entered(codMinimum, "Minimum COD fee");
        TaxRatePercent = Money.Percent(taxRatePercent, "Tax rate");
        TaxName = Required(taxName, "Tax name", 20);
        SplitIntraStateTax = splitIntraState;
        SellerName = Required(sellerName, "Company name", 160);
        var taxId = Optional(sellerTaxId, "Tax registration number", 20)?.ToUpperInvariant();
        if (taxId is not null && splitIntraState && !GstinPattern().IsMatch(taxId))
            throw new DomainValidationException("Enter the 15-character GSTIN (for example 06ABCDE1234F1Z5).");
        SellerTaxId = taxId;
        SellerAddress = Optional(sellerAddress, "Company address", MaxTextLength);
        if (splitIntraState && sellerStateId is null) throw new DomainValidationException("Choose the company's registered state, so tax within that state can be split.");
        SellerStateId = sellerStateId;
        SellerStateName = Optional(sellerStateName, "State", 120);
        if (paymentTermsDays is < 0 or > 365) throw new DomainValidationException("Payment terms must be between 0 and 365 days.");
        PaymentTermsDays = paymentTermsDays;
        InvoiceFooter = Optional(invoiceFooter, "Invoice footer", MaxTextLength);
        UpdatedUtc = DateTime.UtcNow;
        UpdatedByUserId = userId;
    }

    /// <summary>Tax inside the seller's state is split only when configured and the place of supply is known to be that state.</summary>
    public bool IsIntraState(Guid? placeOfSupplyStateId) => SplitIntraStateTax && SellerStateId is not null && placeOfSupplyStateId == SellerStateId;

    private static string Required(string? value, string field, int max) =>
        Optional(value, field, max) ?? throw new DomainValidationException($"{field} is required.");

    private static string? Optional(string? value, string field, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > max) throw new DomainValidationException($"{field} cannot exceed {max} characters.");
        return v;
    }

    /// <summary>Format check for an Indian GSTIN (15 characters). Does not verify registration.</summary>
    public static bool IsValidGstin(string? value) => value is not null && GstinPattern().IsMatch(value);

    [GeneratedRegex("^[0-9]{2}[A-Z]{5}[0-9]{4}[A-Z][1-9A-Z]Z[0-9A-Z]$")]
    private static partial Regex GstinPattern();
}

/// <summary>Everything the calculator needs, already resolved (rate, zone, settings, bill-to state).</summary>
public sealed record ChargeInput(
    decimal Freight, decimal FuelSurchargePercent, PaymentMode PaymentMode, decimal CodAmount, decimal CodFeePercent, decimal CodMinimumFee,
    decimal AdditionalCharges, decimal Discount, decimal TaxRatePercent, bool IntraState);

public sealed record ChargeBreakdown(
    decimal Freight, decimal FuelSurcharge, decimal CodFee, decimal AdditionalCharges, decimal Discount,
    decimal Taxable, decimal TaxRatePercent, decimal Cgst, decimal Sgst, decimal Igst, decimal Total)
{
    public decimal Tax => Cgst + Sgst + Igst;
}

/// <summary>Courier charge arithmetic. All amounts are decimal and rounded to 2 places at each printed line.</summary>
public static class ChargeCalculator
{
    public static ChargeBreakdown Calculate(ChargeInput i)
    {
        var freight = Money.Round(i.Freight);
        var fuel = Money.Round(freight * i.FuelSurchargePercent / 100m);
        var cod = i.PaymentMode == PaymentMode.CashOnDelivery
            ? Money.Round(Math.Max(i.CodAmount * i.CodFeePercent / 100m, i.CodMinimumFee))
            : 0m;
        return Totals(freight, fuel, cod, i.AdditionalCharges, i.Discount, i.TaxRatePercent, i.IntraState);
    }

    /// <summary>Taxable value and tax from already-priced lines. Intra-state tax is split into two equal halves.</summary>
    public static ChargeBreakdown Totals(decimal freight, decimal fuel, decimal codFee, decimal additional, decimal discount, decimal taxRatePercent, bool intraState)
    {
        additional = Money.Round(additional);
        discount = Money.Round(discount);
        var gross = freight + fuel + codFee + additional;
        if (discount > gross) throw new BusinessRuleException("The discount cannot be more than the charges before tax.");
        var taxable = gross - discount;
        decimal cgst = 0, sgst = 0, igst = 0;
        if (intraState)
        {
            cgst = Money.Round(taxable * taxRatePercent / 200m);
            sgst = cgst;
        }
        else igst = Money.Round(taxable * taxRatePercent / 100m);
        return new ChargeBreakdown(freight, fuel, codFee, additional, discount, taxable, taxRatePercent, cgst, sgst, igst, taxable + cgst + sgst + igst);
    }
}

/// <summary>
/// The priced charges of one shipment. Recalculated automatically when the booking changes, keeping manual additional
/// charges and discounts, until the shipment is invoiced; then it is locked to the invoiced amounts.
/// </summary>
public sealed class ShipmentCharge
{
    public const int MaxNoteLength = 200;

    private ShipmentCharge() { }

    public Guid ShipmentId { get; private set; }
    public PricingZone Zone { get; private set; }
    public ServiceType ServiceType { get; private set; }
    public decimal ChargeableWeightKg { get; private set; }
    public Guid? RateCardId { get; private set; }
    /// <summary>Set when the freight came from the customer's contract rate instead of a standard rate card.</summary>
    public Guid? CustomerRateId { get; private set; }
    /// <summary>The customer's freight discount applied to the standard rate (0 when none, or when a contract rate applied).</summary>
    public decimal FreightDiscountPercent { get; private set; }
    public decimal Freight { get; private set; }
    public decimal FuelSurchargePercent { get; private set; }
    public decimal FuelSurcharge { get; private set; }
    public decimal CodFee { get; private set; }
    public decimal AdditionalCharges { get; private set; }
    public string? AdditionalChargesNote { get; private set; }
    public decimal Discount { get; private set; }
    public string? DiscountReason { get; private set; }
    public decimal TaxableAmount { get; private set; }
    public decimal TaxRatePercent { get; private set; }
    public decimal Cgst { get; private set; }
    public decimal Sgst { get; private set; }
    public decimal Igst { get; private set; }
    public decimal Total { get; private set; }
    public DateTime CalculatedUtc { get; private set; } = DateTime.UtcNow;
    public string? AdjustedByUserId { get; private set; }
    public DateTime? AdjustedUtc { get; private set; }
    /// <summary>Set while the shipment is on a valid invoice; the charges cannot change until it is voided.</summary>
    public Guid? InvoiceId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public bool Locked => InvoiceId is not null;
    public decimal Tax => Cgst + Sgst + Igst;

    public static ShipmentCharge Create(Guid shipmentId) => new() { ShipmentId = shipmentId };

    /// <summary>Applies a fresh calculation from the rate card, keeping the manual additional charges and discount.</summary>
    public void Reprice(PricingZone zone, ServiceType service, decimal chargeableKg, RateCard rate, BillingSettings settings,
        PaymentMode mode, decimal codAmount, bool intraState) =>
        Reprice(zone, service, chargeableKg, new FreightQuote(rate.FreightFor(chargeableKg), rate.Id, null, 0m), settings, mode, codAmount, intraState);

    /// <summary>Applies a fresh calculation from a resolved freight (standard card, discounted card or customer contract rate).</summary>
    public void Reprice(PricingZone zone, ServiceType service, decimal chargeableKg, FreightQuote freight, BillingSettings settings,
        PaymentMode mode, decimal codAmount, bool intraState)
    {
        EnsureUnlocked();
        var b = ChargeCalculator.Calculate(new ChargeInput(freight.Freight, settings.FuelSurchargePercent, mode, codAmount,
            settings.CodFeePercent, settings.CodMinimumFee, AdditionalCharges, Discount, settings.TaxRatePercent, intraState));
        Zone = zone;
        ServiceType = service;
        ChargeableWeightKg = chargeableKg;
        RateCardId = freight.RateCardId;
        CustomerRateId = freight.CustomerRateId;
        FreightDiscountPercent = freight.DiscountPercent;
        FuelSurchargePercent = settings.FuelSurchargePercent;
        Apply(b);
        CalculatedUtc = DateTime.UtcNow;
    }

    /// <summary>Manual additional charges and discount (with reasons), then recalculates totals from the stored lines.</summary>
    public void Adjust(decimal additionalCharges, string? additionalNote, decimal discount, string? discountReason, bool intraState, string userId)
    {
        EnsureUnlocked();
        Money.Entered(additionalCharges, "Additional charges");
        Money.Entered(discount, "Discount");
        var note = Clean(additionalNote);
        var reason = Clean(discountReason);
        if (additionalCharges > 0 && note is null) throw new DomainValidationException("Say what the additional charges are for.");
        if (discount > 0 && reason is null) throw new DomainValidationException("Give a reason for the discount.");
        var b = ChargeCalculator.Totals(Freight, FuelSurcharge, CodFee, additionalCharges, discount, TaxRatePercent, intraState);
        AdditionalCharges = additionalCharges;
        AdditionalChargesNote = additionalCharges > 0 ? note : null;
        Discount = discount;
        DiscountReason = discount > 0 ? reason : null;
        Apply(b);
        AdjustedByUserId = userId;
        AdjustedUtc = DateTime.UtcNow;
    }

    /// <summary>Recomputes tax for the invoice's place of supply and locks the charges to that invoice.</summary>
    public void LockToInvoice(Guid invoiceId, bool intraState)
    {
        EnsureUnlocked();
        Apply(ChargeCalculator.Totals(Freight, FuelSurcharge, CodFee, AdditionalCharges, Discount, TaxRatePercent, intraState));
        InvoiceId = invoiceId;
    }

    public void Unlock() => InvoiceId = null;

    private void Apply(ChargeBreakdown b)
    {
        Freight = b.Freight;
        FuelSurcharge = b.FuelSurcharge;
        CodFee = b.CodFee;
        TaxableAmount = b.Taxable;
        TaxRatePercent = b.TaxRatePercent;
        Cgst = b.Cgst;
        Sgst = b.Sgst;
        Igst = b.Igst;
        Total = b.Total;
    }

    private void EnsureUnlocked()
    {
        if (Locked) throw new BusinessRuleException("These charges are on an invoice. Void the invoice before changing them.");
    }

    private static string? Clean(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > MaxNoteLength) throw new DomainValidationException($"Notes cannot exceed {MaxNoteLength} characters.");
        return v;
    }
}

public enum InvoiceStatus { Issued, PartiallyPaid, Paid, Void }

/// <summary>Who pays the freight: the sender for prepaid and cash-on-delivery bookings, the receiver for to-pay bookings.</summary>
public enum BillToParty { Sender, Receiver }

public enum PaymentKind { Payment, Refund, Adjustment }

public enum PaymentMethod { Cash, Upi, Card, BankTransfer, Cheque, Other }

/// <summary>The billed party as printed on the invoice (a snapshot: later edits to the shipment do not change it).</summary>
public sealed record BillingParty
{
    public string Name { get; init; } = "";
    public string? Company { get; init; }
    public string? Address { get; init; }
    public string? Mobile { get; init; }
    public string? Email { get; init; }
    public string? TaxId { get; init; }
    public string? StateName { get; init; }

    public static BillingParty Create(string name, string? company, string? address, string? mobile, string? email, string? taxId, string? stateName)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainValidationException("The billed party's name is required.");
        return new BillingParty
        {
            Name = Limit(name, 160, "Name")!, Company = Limit(company, 160, "Company"), Address = Limit(address, 400, "Address"),
            Mobile = Limit(mobile, 20, "Mobile"), Email = Limit(email, 254, "Email"), TaxId = Limit(taxId, 20, "Tax registration number")?.ToUpperInvariant(),
            StateName = Limit(stateName, 120, "State"),
        };
    }

    private static string? Limit(string? value, int max, string field)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var v = value.Trim();
        if (v.Length > max) throw new DomainValidationException($"{field} cannot exceed {max} characters.");
        return v;
    }
}

/// <summary>
/// A tax invoice for one or more shipments. Payments, refunds and adjustments are appended, never edited. An invoice
/// with money still held (payments minus refunds) cannot be voided; a void invoice keeps its number and lines for audit.
/// </summary>
public sealed class Invoice
{
    public const int MaxItems = 100;

    private Invoice() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string Number { get; private set; } = "";
    public Guid BranchId { get; private set; }
    public DateTime IssuedUtc { get; private set; } = DateTime.UtcNow;
    public DateOnly IssueDate { get; private set; }
    public DateOnly DueDate { get; private set; }
    public BillToParty BillToParty { get; private set; }
    public BillingParty BillTo { get; private set; } = new();
    /// <summary>The customer account billed, when the shipments belong to one (Phase 11). Older invoices have none.</summary>
    public Guid? CustomerId { get; private set; }
    public bool IntraState { get; private set; }
    public string TaxName { get; private set; } = "";
    public string SellerName { get; private set; } = "";
    public string? SellerTaxId { get; private set; }
    public string? SellerAddress { get; private set; }
    public string? SellerStateName { get; private set; }
    public decimal TaxableAmount { get; private set; }
    public decimal Cgst { get; private set; }
    public decimal Sgst { get; private set; }
    public decimal Igst { get; private set; }
    public decimal Total { get; private set; }
    public decimal AmountPaid { get; private set; }
    public decimal AmountRefunded { get; private set; }
    public decimal AmountAdjusted { get; private set; }
    public InvoiceStatus Status { get; private set; } = InvoiceStatus.Issued;
    public string? Notes { get; private set; }
    public string CreatedByUserId { get; private set; } = "";
    public string? VoidReason { get; private set; }
    public DateTime? VoidedUtc { get; private set; }
    public string? VoidedByUserId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public ICollection<InvoiceItem> Items { get; private set; } = new List<InvoiceItem>();
    public ICollection<InvoicePayment> Payments { get; private set; } = new List<InvoicePayment>();

    /// <summary>Still to be received: total less adjustments less money held (payments minus refunds).</summary>
    public decimal Balance => Total - AmountAdjusted - (AmountPaid - AmountRefunded);
    public decimal Tax => Cgst + Sgst + Igst;

    /// <summary>Issues an invoice for priced shipments. Each charge is locked to this invoice with tax for its place of supply.</summary>
    /// <remarks>The seller's details, tax name and payment terms are copied from <paramref name="settings"/>, so later settings changes do not alter issued invoices.</remarks>
    public static Invoice Issue(string number, Guid branchId, DateOnly issueDate, BillToParty party, BillingParty billTo, bool intraState,
        BillingSettings settings, IReadOnlyList<(Shipment Shipment, ShipmentCharge Charge)> lines, string? notes, string userId,
        Customer? customer = null)
    {
        if (lines.Count == 0) throw new DomainValidationException("Choose at least one shipment to invoice.");
        if (lines.Count > MaxItems) throw new DomainValidationException($"An invoice can include at most {MaxItems} shipments.");
        if (lines.Select(l => l.Shipment.Id).Distinct().Count() != lines.Count) throw new DomainValidationException("Each shipment can appear only once.");
        if (notes?.Trim().Length > 500) throw new DomainValidationException("Notes cannot exceed 500 characters.");
        var invoice = new Invoice
        {
            Number = number, BranchId = branchId, IssueDate = issueDate, DueDate = customer?.DueDate(issueDate, settings.PaymentTermsDays) ?? issueDate.AddDays(settings.PaymentTermsDays), BillToParty = party,
            CustomerId = customer?.Id,
            BillTo = billTo, IntraState = intraState, TaxName = settings.TaxName, CreatedByUserId = userId,
            SellerName = settings.SellerName, SellerTaxId = settings.SellerTaxId, SellerAddress = settings.SellerAddress, SellerStateName = settings.SellerStateName,
            Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(),
        };
        foreach (var (s, c) in lines)
        {
            if (s.Status == ShipmentStatus.Cancelled) throw new BusinessRuleException($"{s.TrackingNumber} is cancelled and cannot be invoiced.");
            if (c.ShipmentId != s.Id) throw new InvalidOperationException("Charge does not belong to the shipment.");
            c.LockToInvoice(invoice.Id, intraState);
            invoice.Items.Add(new InvoiceItem(invoice.Id, s, c));
        }
        invoice.TaxableAmount = invoice.Items.Sum(i => i.TaxableAmount);
        invoice.Cgst = invoice.Items.Sum(i => i.Cgst);
        invoice.Sgst = invoice.Items.Sum(i => i.Sgst);
        invoice.Igst = invoice.Items.Sum(i => i.Igst);
        invoice.Total = invoice.Items.Sum(i => i.Total);
        invoice.UpdateStatus();
        return invoice;
    }

    public InvoicePayment Record(PaymentKind kind, PaymentMethod? method, decimal amount, string? reference, DateOnly receivedOn, string? notes,
        Guid idempotencyKey, string userId)
    {
        if (Status == InvoiceStatus.Void) throw new BusinessRuleException("This invoice is void.");
        Money.Entered(amount, "Amount", allowZero: false);
        if (idempotencyKey == Guid.Empty) throw new DomainValidationException("A request key is required.");
        var held = AmountPaid - AmountRefunded;
        switch (kind)
        {
            case PaymentKind.Payment when amount > Balance:
                throw new BusinessRuleException($"The amount is more than the balance due ({Balance:0.00}).");
            case PaymentKind.Refund when amount > held:
                throw new BusinessRuleException($"A refund cannot be more than the money received ({held:0.00}).");
            case PaymentKind.Adjustment when amount > Balance:
                throw new BusinessRuleException($"An adjustment cannot be more than the balance due ({Balance:0.00}).");
        }
        if (kind != PaymentKind.Adjustment && method is null) throw new DomainValidationException("Choose how the money was paid.");
        if (kind == PaymentKind.Adjustment && string.IsNullOrWhiteSpace(notes)) throw new DomainValidationException("Give a reason for the adjustment.");
        if (kind == PaymentKind.Refund && string.IsNullOrWhiteSpace(notes)) throw new DomainValidationException("Give a reason for the refund.");
        var payment = new InvoicePayment(Id, kind, kind == PaymentKind.Adjustment ? null : method, amount, reference, receivedOn, notes, idempotencyKey, userId);
        Payments.Add(payment);
        switch (kind)
        {
            case PaymentKind.Payment: AmountPaid += amount; break;
            case PaymentKind.Refund: AmountRefunded += amount; break;
            default: AmountAdjusted += amount; break;
        }
        UpdateStatus();
        return payment;
    }

    /// <summary>Voids the invoice. Money received must be refunded first. The caller unlocks the shipment charges.</summary>
    public void Void(string reason, string userId)
    {
        if (Status == InvoiceStatus.Void) throw new BusinessRuleException("This invoice is already void.");
        if (AmountPaid - AmountRefunded != 0) throw new BusinessRuleException("Refund the money received before voiding this invoice.");
        if (string.IsNullOrWhiteSpace(reason) || reason.Trim().Length < 3) throw new DomainValidationException("Give a reason for voiding the invoice.");
        if (reason.Trim().Length > 500) throw new DomainValidationException("The reason cannot exceed 500 characters.");
        Status = InvoiceStatus.Void;
        VoidReason = reason.Trim();
        VoidedUtc = DateTime.UtcNow;
        VoidedByUserId = userId;
        foreach (var item in Items) item.Deactivate();
    }

    private void UpdateStatus()
    {
        if (Status == InvoiceStatus.Void) return;
        Status = Balance <= 0 ? InvoiceStatus.Paid : AmountPaid - AmountRefunded > 0 || AmountAdjusted > 0 ? InvoiceStatus.PartiallyPaid : InvoiceStatus.Issued;
    }
}

/// <summary>One shipment on an invoice, with the charge lines as invoiced.</summary>
public sealed class InvoiceItem
{
    private InvoiceItem() { }

    internal InvoiceItem(Guid invoiceId, Shipment s, ShipmentCharge c)
    {
        InvoiceId = invoiceId;
        ShipmentId = s.Id;
        TrackingNumber = s.TrackingNumber;
        Description = $"{s.ServiceType} courier, {s.OriginCity} to {s.DestinationCity}, {c.ChargeableWeightKg:0.###} kg";
        if (Description.Length > 300) Description = Description[..300];
        Freight = c.Freight;
        FuelSurcharge = c.FuelSurcharge;
        CodFee = c.CodFee;
        AdditionalCharges = c.AdditionalCharges;
        Discount = c.Discount;
        TaxableAmount = c.TaxableAmount;
        TaxRatePercent = c.TaxRatePercent;
        Cgst = c.Cgst;
        Sgst = c.Sgst;
        Igst = c.Igst;
        Total = c.Total;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid InvoiceId { get; private set; }
    public Guid ShipmentId { get; private set; }
    public string TrackingNumber { get; private set; } = "";
    public string Description { get; private set; } = "";
    public decimal Freight { get; private set; }
    public decimal FuelSurcharge { get; private set; }
    public decimal CodFee { get; private set; }
    public decimal AdditionalCharges { get; private set; }
    public decimal Discount { get; private set; }
    public decimal TaxableAmount { get; private set; }
    public decimal TaxRatePercent { get; private set; }
    public decimal Cgst { get; private set; }
    public decimal Sgst { get; private set; }
    public decimal Igst { get; private set; }
    public decimal Total { get; private set; }
    /// <summary>False once the invoice is void, so the shipment can be invoiced again (enforced by a filtered unique index).</summary>
    public bool IsActive { get; private set; } = true;

    internal void Deactivate() => IsActive = false;
}

/// <summary>Money received, refunded or adjusted against an invoice. Immutable once recorded.</summary>
public sealed class InvoicePayment
{
    public const int MaxReferenceLength = 100;

    private InvoicePayment() { }

    internal InvoicePayment(Guid invoiceId, PaymentKind kind, PaymentMethod? method, decimal amount, string? reference, DateOnly receivedOn,
        string? notes, Guid idempotencyKey, string userId)
    {
        if (reference?.Trim().Length > MaxReferenceLength) throw new DomainValidationException($"The reference cannot exceed {MaxReferenceLength} characters.");
        if (notes?.Trim().Length > 500) throw new DomainValidationException("Notes cannot exceed 500 characters.");
        InvoiceId = invoiceId;
        Kind = kind;
        Method = method;
        Amount = amount;
        Reference = string.IsNullOrWhiteSpace(reference) ? null : reference.Trim();
        ReceivedOn = receivedOn;
        Notes = string.IsNullOrWhiteSpace(notes) ? null : notes.Trim();
        IdempotencyKey = idempotencyKey;
        RecordedByUserId = userId;
    }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid InvoiceId { get; private set; }
    public PaymentKind Kind { get; private set; }
    public PaymentMethod? Method { get; private set; }
    public decimal Amount { get; private set; }
    public string? Reference { get; private set; }
    public DateOnly ReceivedOn { get; private set; }
    public string? Notes { get; private set; }
    /// <summary>Client-generated key: repeating the same request (double click, retry) records the payment once.</summary>
    public Guid IdempotencyKey { get; private set; }
    public string RecordedByUserId { get; private set; } = "";
    public DateTime RecordedUtc { get; private set; } = DateTime.UtcNow;
}

public enum CodStatus { Collected, Deposited, Remitted }

/// <summary>
/// Cash collected on delivery for the sender. The agent collects it at the door, hands it in at the branch (Deposited),
/// and the company pays it out to the sender (Remitted, with a payment reference).
/// </summary>
public sealed class CodCollection
{
    private CodCollection() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShipmentId { get; private set; }
    public decimal Amount { get; private set; }
    public DateTime CollectedUtc { get; private set; }
    public string? CollectedByUserId { get; private set; }
    public Guid? BranchId { get; private set; }
    public CodStatus Status { get; private set; } = CodStatus.Collected;
    public DateTime? DepositedUtc { get; private set; }
    public string? DepositedByUserId { get; private set; }
    public DateTime? RemittedUtc { get; private set; }
    public string? RemittedByUserId { get; private set; }
    public string? RemittanceReference { get; private set; }
    public byte[] RowVersion { get; private set; } = [];

    public static CodCollection Collect(Guid shipmentId, decimal amount, DateTime collectedUtc, string? agentUserId, Guid? branchId)
    {
        Money.Entered(amount, "COD amount", allowZero: false);
        return new CodCollection { ShipmentId = shipmentId, Amount = amount, CollectedUtc = collectedUtc, CollectedByUserId = agentUserId, BranchId = branchId };
    }

    public void Deposit(string userId)
    {
        if (Status != CodStatus.Collected) throw new BusinessRuleException("This cash has already been handed in.");
        Status = CodStatus.Deposited;
        DepositedUtc = DateTime.UtcNow;
        DepositedByUserId = userId;
    }

    public void Remit(string reference, string userId)
    {
        if (Status == CodStatus.Remitted) throw new BusinessRuleException("This cash has already been paid to the sender.");
        if (Status != CodStatus.Deposited) throw new BusinessRuleException("Hand the cash in at the branch before paying it to the sender.");
        if (string.IsNullOrWhiteSpace(reference)) throw new DomainValidationException("Enter the payment reference used to pay the sender.");
        if (reference.Trim().Length > 100) throw new DomainValidationException("The reference cannot exceed 100 characters.");
        Status = CodStatus.Remitted;
        RemittedUtc = DateTime.UtcNow;
        RemittedByUserId = userId;
        RemittanceReference = reference.Trim();
    }
}
