using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin.Customers;

public partial class CustomerDetails
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    [SupplyParameterFromQuery(Name = "tab")] public string? TabQuery { get; set; }

    private static readonly (string Code, string Label)[] Tabs =
        [("overview", "Overview"), ("shipments", "Shipments"), ("invoices", "Invoices"), ("pricing", "Pricing"), ("activity", "Activity")];
    private const int ListPageSize = 20;

    private CustomerDetailsDto? c;
    private ApiProblem? loadProblem, problem, dialogProblem;
    private bool isAdmin, busy, listLoading;
    private string tab = "overview";

    private List<ShipmentListItemDto> shipments = [];
    private List<InvoiceListItemDto> invoices = [];
    private List<CustomerActivityDto>? activity;
    private int listPage = 1, listTotal;
    private string note = "";

    protected override async Task OnParametersSetAsync()
    {
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        if (Tabs.Any(t => t.Code == TabQuery)) tab = TabQuery!;
        try
        {
            c = await Api.GetCustomerAsync(Id);
            loadProblem = null;
            await LoadTabAsync();
        }
        catch (Exception ex) { loadProblem = ApiProblem.From(ex); }
    }

    private async Task SelectTab(string code)
    {
        if (tab == code) return;
        tab = code;
        listPage = 1;
        await LoadTabAsync();
    }

    /// <summary>Arrow keys, Home and End move between tabs (only the selected tab is in the tab order).</summary>
    private async Task TabKeyAsync(KeyboardEventArgs e)
    {
        var index = Array.FindIndex(Tabs, t => t.Code == tab);
        var next = e.Key switch
        {
            "ArrowRight" => (index + 1) % Tabs.Length,
            "ArrowLeft" => (index - 1 + Tabs.Length) % Tabs.Length,
            "Home" => 0,
            "End" => Tabs.Length - 1,
            _ => -1,
        };
        if (next < 0) return;
        await SelectTab(Tabs[next].Code);
        StateHasChanged();
        await JS.InvokeVoidAsync("ctPortal.focus", $"#tab-{Tabs[next].Code}");
    }

    private async Task LoadTabAsync()
    {
        problem = null;
        try
        {
            switch (tab)
            {
                case "shipments":
                    listLoading = true;
                    var s = await Api.GetShipmentsAsync(new ShipmentListQuery { CustomerId = Id, Page = listPage, PageSize = ListPageSize });
                    (shipments, listTotal) = (s.Items, s.TotalCount);
                    break;
                case "invoices":
                    listLoading = true;
                    var i = await Api.GetInvoicesAsync(page: listPage, pageSize: ListPageSize, customerId: Id);
                    (invoices, listTotal) = (i.Items, i.TotalCount);
                    break;
                case "activity":
                    activity = await Api.GetCustomerActivityAsync(Id, 100);
                    break;
            }
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { listLoading = false; }
    }

    private async Task GoToListPage(int value)
    {
        listPage = value;
        await LoadTabAsync();
    }

    /// <summary>Runs a change; on success shows the updated account and closes the dialog, otherwise keeps it open with the reason.</summary>
    private async Task<bool> ChangeAsync(Func<Task<CustomerDetailsDto>> call, string success)
    {
        if (busy) return false;
        busy = true;
        dialogProblem = null;
        try
        {
            c = await call();
            Toasts.Success(success);
            if (tab == "activity") activity = await Api.GetCustomerActivityAsync(Id, 100);
            return true;
        }
        catch (Exception ex)
        {
            dialogProblem = ApiProblem.From(ex);
            if (dialogProblem.IsConflict && c is not null)
            {
                try { c = await Api.GetCustomerAsync(Id); } catch (Exception) { /* keep the shown version */ }
            }
            return false;
        }
        finally { busy = false; }
    }

    // ------------------------------------------------------------ status
    private bool statusOpen;
    private string newStatus = "OnHold", statusReason = "";
    private string StatusTitle => newStatus switch { "OnHold" => "Put this account on hold?", "Closed" => "Close this account?", _ => c?.Status == "Closed" ? "Reopen this account?" : "Release the hold?" };
    private string StatusConfirm => newStatus switch { "OnHold" => "Put on hold", "Closed" => "Close account", _ => c?.Status == "Closed" ? "Reopen" : "Release hold" };
    private string StatusHelp => newStatus switch
    {
        "OnHold" => "New bookings for this account are refused until the hold is released. Shipments already booked carry on, and payments can still be recorded.",
        "Closed" => "The account leaves the open list and cannot be used for bookings. Its history, invoices and payments stay on record, and an administrator can reopen it.",
        _ => "The account can be used for bookings again.",
    };

    private void OpenStatus(string status)
    {
        (newStatus, statusReason, dialogProblem, statusOpen) = (status, "", null, true);
    }

    private async Task SaveStatusAsync()
    {
        var text = newStatus switch { "OnHold" => "Account put on hold.", "Closed" => "Account closed.", _ => "Account is active." };
        if (await ChangeAsync(() => Api.SetCustomerStatusAsync(Id, new CustomerStatusRequest(newStatus, statusReason.Trim(), c!.RowVersion)), text)) statusOpen = false;
    }

    // ------------------------------------------------------------ terms
    private bool termsOpen;
    private decimal termsLimit, termsDiscount;
    private int? termsDays;

    private void OpenTerms()
    {
        if (c is null) return;
        (termsLimit, termsDays, termsDiscount, dialogProblem, termsOpen) = (c.Credit.CreditLimit, c.Credit.PaymentTermsDays, c.Credit.FreightDiscountPercent, null, true);
    }

    private async Task SaveTermsAsync()
    {
        if (await ChangeAsync(() => Api.SetCustomerTermsAsync(Id, new CustomerTermsRequest(termsLimit, termsDays, termsDiscount, c!.RowVersion)), "Credit terms saved.")) termsOpen = false;
    }

    // ------------------------------------------------------------ addresses
    private bool addressOpen;
    private CustomerAddressDto? editingAddress, removing;
    private AddressModel addr = new();

    private void OpenAddress(CustomerAddressDto? a)
    {
        editingAddress = a;
        addr = a is null ? new AddressModel { IsDefault = c?.Addresses.Count == 0 }
            : new AddressModel { Label = a.Label, ContactName = a.ContactName, Mobile = a.Mobile, AddressLine1 = a.AddressLine1, AddressLine2 = a.AddressLine2, CityId = a.CityId, PostalCode = a.PostalCode, IsDefault = a.IsDefault };
        dialogProblem = null;
        addressOpen = true;
    }

    private async Task SaveAddressAsync()
    {
        var request = new CustomerAddressRequest(Blank(addr.Label), Blank(addr.ContactName), Blank(addr.Mobile), addr.AddressLine1.Trim(), Blank(addr.AddressLine2),
            addr.CityId ?? Guid.Empty, addr.PostalCode.Trim(), addr.IsDefault);
        var ok = editingAddress is { } a
            ? await ChangeAsync(() => Api.UpdateCustomerAddressAsync(Id, a.Id, request), "Address saved.")
            : await ChangeAsync(() => Api.AddCustomerAddressAsync(Id, request), "Address added.");
        if (ok) addressOpen = false;
    }

    private async Task RemoveAddressAsync()
    {
        if (removing is not { } a) return;
        if (await ChangeAsync(() => Api.RemoveCustomerAddressAsync(Id, a.Id), "Address removed.")) removing = null;
    }

    // ------------------------------------------------------------ contract rates
    private bool rateOpen;
    private CustomerRateDto? editingRate;
    private RateModel rate = new();

    private void OpenRate(CustomerRateDto? r)
    {
        editingRate = r;
        rate = r is null ? new RateModel()
            : new RateModel { ServiceType = r.ServiceType, Zone = r.Zone, BaseWeightKg = r.BaseWeightKg, BasePrice = r.BasePrice, StepKg = r.AdditionalWeightStepKg, StepPrice = r.AdditionalStepPrice, MinimumCharge = r.MinimumCharge, IsActive = r.IsActive };
        dialogProblem = null;
        rateOpen = true;
    }

    private async Task SaveRateAsync()
    {
        var request = new CustomerRateRequest(rate.ServiceType, rate.Zone, rate.BaseWeightKg, rate.BasePrice, rate.StepKg, rate.StepPrice, rate.MinimumCharge, rate.IsActive);
        if (await ChangeAsync(() => Api.SetCustomerRateAsync(Id, request), "Contract rate saved.")) rateOpen = false;
    }

    // ------------------------------------------------------------ notes
    private async Task AddNoteAsync()
    {
        if (busy || note.Trim().Length == 0) return;
        busy = true;
        problem = null;
        try
        {
            await Api.AddCustomerNoteAsync(Id, new CustomerNoteRequest(note.Trim()));
            note = "";
            activity = await Api.GetCustomerActivityAsync(Id, 100);
            Toasts.Success("Note added.");
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class AddressModel
    {
        public string? Label { get; set; }
        public string? ContactName { get; set; }
        public string? Mobile { get; set; }
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public Guid? CityId { get; set; }
        public string PostalCode { get; set; } = "";
        public bool IsDefault { get; set; }
    }

    private sealed class RateModel
    {
        public string ServiceType { get; set; } = "Express";
        public string Zone { get; set; } = "National";
        public decimal BaseWeightKg { get; set; } = 0.5m;
        public decimal BasePrice { get; set; }
        public decimal StepKg { get; set; } = 0.5m;
        public decimal StepPrice { get; set; }
        public decimal MinimumCharge { get; set; }
        public bool IsActive { get; set; } = true;
    }
}
