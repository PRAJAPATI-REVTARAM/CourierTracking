using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Billing;

/// <summary>Billing settings (tax, surcharges, seller details) and rate cards. Administrators only.</summary>
public sealed class BillingAdminService(AppDbContext db)
{
    public async Task<BillingSettingsDto> SettingsAsync(CancellationToken ct)
    {
        var s = await db.BillingSettings.AsNoTracking().SingleOrDefaultAsync(ct) ?? BillingSettings.CreateDefault();
        return new BillingSettingsDto(s.FuelSurchargePercent, s.CodFeePercent, s.CodMinimumFee, s.TaxName, s.TaxRatePercent, s.SplitIntraStateTax,
            s.SellerName, s.SellerTaxId, s.SellerAddress, s.SellerStateId, s.SellerStateName, s.PaymentTermsDays, s.InvoiceFooter, s.UpdatedUtc,
            BillingText.Version(s.RowVersion));
    }

    /// <summary>New rates apply to bookings priced from now on; existing charges keep their price until repriced.</summary>
    public async Task SaveSettingsAsync(UpdateBillingSettingsRequest r, string userId, CancellationToken ct)
    {
        var s = await db.BillingSettings.SingleOrDefaultAsync(ct);
        if (s is null) { s = BillingSettings.CreateDefault(); db.BillingSettings.Add(s); }
        else BillingText.ExpectVersion(db, s, r.RowVersion);
        string? stateName = null;
        if (r.SellerStateId is Guid stateId)
            stateName = await db.States.AsNoTracking().Where(x => x.Id == stateId).Select(x => x.Name).SingleOrDefaultAsync(ct)
                        ?? throw new DomainValidationException("Choose a valid state.");
        s.Update(r.FuelSurchargePercent, r.CodFeePercent, r.CodMinimumFee, r.TaxName, r.TaxRatePercent, r.SplitIntraStateTax, r.SellerName, r.SellerTaxId,
            r.SellerAddress, r.SellerStateId, stateName, r.PaymentTermsDays, r.InvoiceFooter, userId);
        try { await BillingText.SaveAsync(db, "The billing settings were changed by someone else. Reload them and try again.", ct); }
        catch (DbUpdateException ex) when (InvoiceService.IsDuplicate(ex))
        {
            throw new Application.Common.ConcurrencyConflictException("The billing settings were created by someone else at the same time. Reload them and try again.");
        }
    }

    public async Task<List<RateCardDto>> RateCardsAsync(CancellationToken ct)
    {
        var cards = await db.RateCards.AsNoTracking().ToListAsync(ct);
        return cards.OrderBy(c => c.ServiceType).ThenBy(c => c.Zone).Select(ToDto).ToList();
    }

    public async Task<Guid> CreateRateCardAsync(SaveRateCardRequest r, string userId, CancellationToken ct)
    {
        var service = BillingText.Parse<ServiceType>(r.ServiceType, "Choose a service type.");
        var zone = BillingText.Parse<PricingZone>(r.Zone, "Choose a zone.");
        if (await db.RateCards.AnyAsync(c => c.ServiceType == service && c.Zone == zone, ct))
            throw new BusinessRuleException($"A rate card for {service} ({PricingZones.Describe(zone)}) already exists. Edit it instead.");
        var card = RateCard.Create(service, zone, r.BaseWeightKg, r.BasePrice, r.AdditionalWeightStepKg, r.AdditionalStepPrice, r.MinimumCharge, r.IsActive, userId);
        db.RateCards.Add(card);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (InvoiceService.IsDuplicate(ex)) { throw new BusinessRuleException("That rate card was just created by someone else. Reload the list."); }
        return card.Id;
    }

    public async Task UpdateRateCardAsync(Guid id, SaveRateCardRequest r, string userId, CancellationToken ct)
    {
        var card = await db.RateCards.SingleOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("Rate card not found.");
        if (!string.Equals(card.ServiceType.ToString(), r.ServiceType, StringComparison.OrdinalIgnoreCase) || !string.Equals(card.Zone.ToString(), r.Zone, StringComparison.OrdinalIgnoreCase))
            throw new DomainValidationException("The service and zone of a rate card cannot be changed. Create a new card instead.");
        BillingText.ExpectVersion(db, card, r.RowVersion);
        card.Update(r.BaseWeightKg, r.BasePrice, r.AdditionalWeightStepKg, r.AdditionalStepPrice, r.MinimumCharge, r.IsActive, userId);
        await BillingText.SaveAsync(db, "The rate card was changed by someone else. Reload it and try again.", ct);
    }

    private static RateCardDto ToDto(RateCard c) => new(c.Id, c.ServiceType.ToString(), c.Zone.ToString(), PricingZones.Describe(c.Zone), c.BaseWeightKg,
        c.BasePrice, c.AdditionalWeightStepKg, c.AdditionalStepPrice, c.MinimumCharge, c.IsActive, c.UpdatedUtc, BillingText.Version(c.RowVersion));
}
