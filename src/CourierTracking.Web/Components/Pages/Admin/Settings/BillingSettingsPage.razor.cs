using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Admin.Settings;

public partial class BillingSettingsPage
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private BillingSettingsDto? form;
    private List<RateCardDto> cards = [];
    private List<StateDto> states = [];
    private ApiProblem? problem, saveProblem, cardProblem;
    private bool busy, cardOpen;

    private string sellerName = "", sellerTaxId = "", sellerAddress = "", sellerStateId = "", invoiceFooter = "", taxName = "GST";
    private int paymentTermsDays;
    private decimal taxRate, fuelPercent, codPercent, codMinimum;
    private bool splitTax;

    private RateCardDto? editing;
    private string cardService = "Standard", cardZone = "Local";
    private decimal cardBaseWeight = 0.5m, cardBasePrice, cardStepWeight = 0.5m, cardStepPrice, cardMinimum;
    private bool cardActive = true;

    protected override async Task OnInitializedAsync()
    {
        try
        {
            var settingsTask = Api.GetBillingSettingsAsync();
            var cardsTask = Api.GetRateCardsAsync();
            var countries = await Api.GetCountriesAsync();
            Fill(await settingsTask);
            cards = await cardsTask;
            // GST place of supply is an Indian rule; offer India's states first, else the first country's.
            var country = countries.FirstOrDefault(c => c.Iso2Code == "IN") ?? countries.FirstOrDefault();
            if (country is not null) states = await Api.GetStatesAsync(country.Id);
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private void Fill(BillingSettingsDto s)
    {
        form = s;
        sellerName = s.SellerName;
        sellerTaxId = s.SellerTaxId ?? "";
        sellerAddress = s.SellerAddress ?? "";
        sellerStateId = s.SellerStateId?.ToString() ?? "";
        invoiceFooter = s.InvoiceFooter ?? "";
        taxName = s.TaxName;
        taxRate = s.TaxRatePercent;
        splitTax = s.SplitIntraStateTax;
        fuelPercent = s.FuelSurchargePercent;
        codPercent = s.CodFeePercent;
        codMinimum = s.CodMinimumFee;
        paymentTermsDays = s.PaymentTermsDays;
    }

    private async Task SaveAsync()
    {
        if (busy || form is null) return;
        busy = true;
        saveProblem = null;
        try
        {
            var saved = await Api.UpdateBillingSettingsAsync(new UpdateBillingSettingsRequest(fuelPercent, codPercent, codMinimum, taxName.Trim(), taxRate, splitTax,
                sellerName.Trim(), Blank(sellerTaxId)?.ToUpperInvariant(), Blank(sellerAddress), Guid.TryParse(sellerStateId, out var st) ? st : null,
                paymentTermsDays, Blank(invoiceFooter), form.RowVersion));
            Fill(saved);
            Toasts.Success("Billing settings saved.");
        }
        catch (Exception ex) { saveProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private void OpenCard(RateCardDto? card)
    {
        editing = card;
        cardProblem = null;
        if (card is null)
        {
            cardService = "Standard";
            cardZone = "Local";
            cardBaseWeight = 0.5m;
            cardStepWeight = 0.5m;
            cardBasePrice = cardStepPrice = cardMinimum = 0;
            cardActive = true;
        }
        else
        {
            cardBaseWeight = card.BaseWeightKg;
            cardBasePrice = card.BasePrice;
            cardStepWeight = card.AdditionalWeightStepKg;
            cardStepPrice = card.AdditionalStepPrice;
            cardMinimum = card.MinimumCharge;
            cardActive = card.IsActive;
        }
        cardOpen = true;
    }

    /// <summary>Preview only; the server's calculation is the one that counts.</summary>
    private decimal Example(decimal kg)
    {
        if (cardStepWeight <= 0) return cardBasePrice;
        var steps = kg <= cardBaseWeight ? 0 : Math.Ceiling((kg - cardBaseWeight) / cardStepWeight);
        return Math.Max(cardMinimum, cardBasePrice + steps * cardStepPrice);
    }

    private async Task SaveCardAsync()
    {
        if (busy) return;
        busy = true;
        cardProblem = null;
        try
        {
            if (editing is null)
                await Api.CreateRateCardAsync(new SaveRateCardRequest(cardService, cardZone, cardBaseWeight, cardBasePrice, cardStepWeight, cardStepPrice, cardMinimum, cardActive));
            else
                await Api.UpdateRateCardAsync(editing.Id, new SaveRateCardRequest(editing.ServiceType, editing.Zone, cardBaseWeight, cardBasePrice, cardStepWeight,
                    cardStepPrice, cardMinimum, cardActive, editing.RowVersion));
            cards = await Api.GetRateCardsAsync();
            cardOpen = false;
            Toasts.Success("Rate card saved. Existing shipments keep their price until repriced.");
        }
        catch (Exception ex) { cardProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
