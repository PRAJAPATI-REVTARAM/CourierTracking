using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;

namespace CourierTracking.Web.Components.Pages.Admin;

// Phase 7: the shipment page's charges panel and customer-message list.
public partial class ManageShipment
{
    private ShipmentChargeDto? charges;
    private List<NotificationMessageDto>? messages;
    private bool adjustOpen;
    private decimal adjustAdditional, adjustDiscount;
    private string adjustNote = "", adjustReason = "";
    private ApiProblem? adjustProblem;

    /// <summary>Panels the caller has no access to are simply not shown; the API decides access.</summary>
    private async Task LoadBillingAsync()
    {
        charges = null;
        messages = null;
        if (s is null || isAgent) return;
        try { charges = await Api.GetShipmentChargesAsync(Id); }
        catch (Exception) { charges = null; }
        if (CanManage)
        {
            try { messages = await Api.GetShipmentNotificationsAsync(Id); }
            catch (Exception) { messages = null; }
        }
    }

    private async Task RepriceAsync()
    {
        if (busy) return;
        busy = true;
        actionProblem = null;
        try
        {
            charges = await Api.RepriceShipmentAsync(Id);
            Toasts.Success(charges.Priced ? $"Repriced: {PortalText.Money(charges.Charges?.Total ?? 0)}." : "No rate card covers this shipment yet.");
        }
        catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private void OpenAdjust()
    {
        if (charges?.Charges is not { } c) return;
        adjustAdditional = c.AdditionalCharges;
        adjustDiscount = c.Discount;
        adjustNote = charges.AdditionalChargesNote ?? "";
        adjustReason = charges.DiscountReason ?? "";
        adjustProblem = null;
        adjustOpen = true;
    }

    private async Task SaveAdjustAsync()
    {
        if (busy || charges is null) return;
        busy = true;
        adjustProblem = null;
        try
        {
            charges = await Api.AdjustShipmentChargesAsync(Id, new AdjustChargesRequest(adjustAdditional, Blank(adjustNote), adjustDiscount, Blank(adjustReason), charges.RowVersion));
            adjustOpen = false;
            Toasts.Success($"Charges updated. Total {PortalText.Money(charges.Charges?.Total ?? 0)}.");
        }
        catch (Exception ex) { adjustProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }
}
