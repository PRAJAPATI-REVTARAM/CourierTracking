using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Shipments;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Billing;

/// <summary>
/// Prices shipments from the rate cards and billing settings. A booking is priced when it is created and repriced only when
/// something that affects the price changes (route, service, weight, payment mode or COD amount) or when someone with
/// billing rights asks for it, so a later rate change never silently alters an agreed price. A shipment with no active rate
/// card for its service and zone stays unpriced; booking is never blocked by missing prices.
/// </summary>
public sealed class PricingService(AppDbContext db, ShipmentPolicy policy)
{
    public async Task<BillingSettings> SettingsAsync(CancellationToken ct) =>
        await db.BillingSettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? BillingSettings.CreateDefault();

    /// <summary>Price a prospective booking without saving anything.</summary>
    public async Task<QuoteDto> QuoteAsync(QuoteRequest r, CancellationToken ct)
    {
        var service = BillingText.Parse<ServiceType>(r.ServiceType, "Choose a service type.");
        var mode = BillingText.Parse<PaymentMode>(r.PaymentMode, "Choose a payment mode.");
        if (r.PackageCount is < 1 or > 999) throw new DomainValidationException("Enter between 1 and 999 packages.");
        if (mode == PaymentMode.CashOnDelivery) Money.Entered(r.CodAmount, "COD amount", allowZero: false);
        var route = await RouteAsync(r.OriginCityId, r.DestinationCityId, ct) ?? throw new DomainValidationException("Choose valid origin and destination cities.");
        // Same weight rules as the booking itself, so the quote matches the price the booking will get.
        var kg = PackageDetails.Create(PackageType.Box, null, r.PackageCount, r.ActualWeightKg, r.LengthCm, r.WidthCm, r.HeightCm, 0m, false, null, policy.Weights).ChargeableWeightKg;
        var zone = PricingZones.Resolve(r.OriginCityId, r.DestinationCityId, route.OriginStateId, route.DestinationStateId, route.OriginCity, route.DestinationCity);
        var freight = await FreightAsync(service, zone, kg, r.CustomerId, ct);
        if (freight is null)
            return new QuoteDto(false, zone.ToString(), PricingZones.Describe(zone), kg, null, $"No active rate card for {service} ({PricingZones.Describe(zone)}). The shipment can be booked and priced later.");
        var settings = await SettingsAsync(ct);
        var partyState = mode == PaymentMode.ToPay ? route.DestinationStateId : route.OriginStateId;
        var b = ChargeCalculator.Calculate(new ChargeInput(freight.Freight, settings.FuelSurchargePercent, mode, mode == PaymentMode.CashOnDelivery ? r.CodAmount : 0m,
            settings.CodFeePercent, settings.CodMinimumFee, 0m, 0m, settings.TaxRatePercent, settings.IsIntraState(partyState)));
        return new QuoteDto(true, zone.ToString(), PricingZones.Describe(zone), kg, BillingText.Lines(b, settings.FuelSurchargePercent, settings.TaxName), null, freight.Basis);
    }

    /// <summary>
    /// Prices a tracked shipment inside the caller's unit of work (the caller saves). Creates, reprices or removes its
    /// charge. Returns the charge, or null when the shipment is unpriced.
    /// </summary>
    public async Task<ShipmentCharge?> ApplyAsync(Shipment s, CancellationToken ct)
    {
        var charge = await db.ShipmentCharges.SingleOrDefaultAsync(c => c.ShipmentId == s.Id, ct);
        if (charge?.Locked == true)
            throw new BusinessRuleException("These charges are on an invoice. Void the invoice before changing the price.");
        var route = await RouteAsync(s.OriginCityId, s.DestinationCityId, ct);
        var zone = PricingZones.Resolve(s.OriginCityId, s.DestinationCityId, route?.OriginStateId, route?.DestinationStateId, s.OriginCity, s.DestinationCity);
        var freight = s.Package.ChargeableWeightKg > 0 ? await FreightAsync(s.ServiceType, zone, s.Package.ChargeableWeightKg, s.CustomerId, ct) : null;
        if (freight is null)
        {
            // No price applies any more. Manual adjustments go with the charge; the shipment shows as unpriced.
            if (charge is not null) db.ShipmentCharges.Remove(charge);
            return null;
        }
        var settings = await SettingsAsync(ct);
        if (charge is null) { charge = ShipmentCharge.Create(s.Id); db.ShipmentCharges.Add(charge); }
        var partyState = s.PaymentMode == PaymentMode.ToPay ? route?.DestinationStateId : route?.OriginStateId;
        charge.Reprice(zone, s.ServiceType, s.Package.ChargeableWeightKg, freight, settings, s.PaymentMode, s.CodAmount, settings.IsIntraState(partyState));
        return charge;
    }

    /// <summary>
    /// The freight for a service, zone and weight: the customer's active contract rate when there is one, otherwise the standard
    /// card less the customer's freight discount. Null when nothing applies (the shipment stays unpriced).
    /// </summary>
    public async Task<FreightQuote?> FreightAsync(ServiceType service, PricingZone zone, decimal chargeableKg, Guid? customerId, CancellationToken ct)
    {
        CustomerRate? contract = null;
        var discount = 0m;
        if (customerId is { } id)
        {
            discount = await db.Customers.AsNoTracking().Where(c => c.Id == id).Select(c => c.FreightDiscountPercent).SingleOrDefaultAsync(ct);
            contract = await db.CustomerRates.AsNoTracking().SingleOrDefaultAsync(r => r.CustomerId == id && r.ServiceType == service && r.Zone == zone && r.IsActive, ct);
        }
        var card = contract is null ? await CardAsync(service, zone, ct) : null;
        return CustomerPricing.Freight(card, contract, discount, chargeableKg);
    }

    /// <summary>True when an edit changes something the price depends on.</summary>
    public static bool PriceInputsChanged(Shipment before, ShipmentDetailsInput after) =>
        before.ServiceType != after.ServiceType || before.PaymentMode != after.PaymentMode || before.CodAmount != after.CodAmount ||
        before.Package.ChargeableWeightKg != after.Package.ChargeableWeightKg ||
        before.OriginCityId != after.Route.OriginCityId || before.DestinationCityId != after.Route.DestinationCityId;

    /// <summary>Whether the billed party of a shipment is in the seller's state (CGST + SGST instead of IGST).</summary>
    public async Task<bool> IsIntraStateAsync(Shipment s, BillToParty party, BillingSettings settings, CancellationToken ct)
    {
        var route = await RouteAsync(s.OriginCityId, s.DestinationCityId, ct);
        return settings.IsIntraState(party == BillToParty.Receiver ? route?.DestinationStateId : route?.OriginStateId);
    }

    public Task<RateCard?> CardAsync(ServiceType service, PricingZone zone, CancellationToken ct) =>
        db.RateCards.AsNoTracking().SingleOrDefaultAsync(c => c.ServiceType == service && c.Zone == zone && c.IsActive, ct);

    private sealed record RouteStates(Guid OriginStateId, Guid DestinationStateId, string OriginCity, string DestinationCity);

    private async Task<RouteStates?> RouteAsync(Guid? originCityId, Guid? destinationCityId, CancellationToken ct)
    {
        if (originCityId is null || destinationCityId is null) return null;
        var cities = await db.Cities.AsNoTracking().Where(c => c.Id == originCityId || c.Id == destinationCityId)
            .Select(c => new { c.Id, c.StateId, c.Name }).ToListAsync(ct);
        var o = cities.SingleOrDefault(c => c.Id == originCityId);
        var d = cities.SingleOrDefault(c => c.Id == destinationCityId);
        return o is null || d is null ? null : new RouteStates(o.StateId, d.StateId, o.Name, d.Name);
    }
}

/// <summary>Who may see and act on billing records. Billing belongs to the branch that booked the shipment.</summary>
public static class BillingScope
{
    /// <summary>Administrators, and branch managers and staff of an active branch. Delivery agents have no billing access.</summary>
    public static bool CanBill(this OperatorScope s) => s.IsAdmin || ((s.IsBranchManager || s.IsStaff) && s.BranchActive && s.BranchId.HasValue);

    /// <summary>Discounts, refunds, adjustments, voids and repricing: administrators and branch managers.</summary>
    public static bool CanApproveBilling(this OperatorScope s) => s.IsAdmin || (s.IsBranchManager && s.BranchActive && s.BranchId.HasValue);

    public static bool CanBillBranch(this OperatorScope s, Guid? branchId) => s.IsAdmin || (s.CanBill() && branchId == s.BranchId);

    /// <summary>Branch filter for lists: null means all branches (administrators).</summary>
    public static Guid? BillingBranch(this OperatorScope s) => s.IsAdmin ? null : s.BranchId;
}

internal static class BillingText
{
    public static T Parse<T>(string? value, string message) where T : struct, Enum =>
        Enum.TryParse<T>(value, ignoreCase: true, out var v) && Enum.IsDefined(v) ? v : throw new DomainValidationException(message);

    public static ChargeLinesDto Lines(ChargeBreakdown b, decimal fuelPercent, string taxName) =>
        new(b.Freight, fuelPercent, b.FuelSurcharge, b.CodFee, b.AdditionalCharges, b.Discount, b.Taxable, taxName, b.TaxRatePercent, b.Cgst, b.Sgst, b.Igst, b.Total);

    public static ChargeLinesDto Lines(ShipmentCharge c, string taxName) =>
        new(c.Freight, c.FuelSurchargePercent, c.FuelSurcharge, c.CodFee, c.AdditionalCharges, c.Discount, c.TaxableAmount, taxName, c.TaxRatePercent, c.Cgst, c.Sgst, c.Igst, c.Total);

    public static string Version(byte[] rowVersion) => Convert.ToBase64String(rowVersion);

    /// <summary>Sets the expected row version for optimistic concurrency. Null or empty means "whatever is current".</summary>
    public static void ExpectVersion<T>(AppDbContext db, T entity, string? rowVersion) where T : class
    {
        if (string.IsNullOrWhiteSpace(rowVersion)) return;
        byte[] expected;
        try { expected = Convert.FromBase64String(rowVersion); }
        catch (FormatException) { throw new DomainValidationException("The record version is not valid. Reload and try again."); }
        db.Entry(entity).Property("RowVersion").OriginalValue = expected;
    }

    public static async Task SaveAsync(AppDbContext db, string conflictMessage, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException(conflictMessage); }
    }
}
