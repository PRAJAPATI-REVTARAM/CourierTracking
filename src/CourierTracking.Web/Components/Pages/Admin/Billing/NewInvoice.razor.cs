using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Billing;

public partial class NewInvoice : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private List<UninvoicedShipmentDto> rows = [];
    private readonly Dictionary<Guid, UninvoicedShipmentDto> selected = [];
    private List<BranchDto> branches = [];
    private ApiProblem? problem, createProblem;
    private string search = "", branchId = "", customerTaxId = "", notes = "";
    private DateOnly issueDate;
    private bool loading = true, busy, isAdmin;
    private CancellationTokenSource? searchDelay;

    private DateOnly Today => Time.Today;

    // Phase 11: "Invoice this account" from a customer's page lists only that account's bookings.
    [SupplyParameterFromQuery(Name = "customer")] public Guid? CustomerQuery { get; set; }

    protected override async Task OnInitializedAsync()
    {
        issueDate = Today;
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        if (isAdmin)
        {
            try { branches = (await Api.GetBranchesAsync()).Where(b => b.IsActive).ToList(); }
            catch (Exception ex) { problem = ApiProblem.From(ex); }
        }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            rows = await Api.GetUninvoicedAsync(string.IsNullOrWhiteSpace(search) ? null : search.Trim(), Guid.TryParse(branchId, out var b) ? b : null, CustomerQuery);
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new CancellationTokenSource();
        var token = searchDelay.Token;
        try { await Task.Delay(300, token); } catch (TaskCanceledException) { return; }
        await LoadAsync();
    }

    /// <summary>
    /// Mirrors the server's rule so the user cannot build an invoice the API will refuse: same branch, party and state, and the
    /// same customer account (account bookings) or the same name and mobile number (walk-in bookings). The two never mix.
    /// </summary>
    private static string Key(UninvoicedShipmentDto r) => r.Account is { } account
        ? string.Join('|', "account", r.BranchCode, account.Id, r.CustomerState ?? "")
        : string.Join('|', "walk-in", r.BranchCode, r.BillToParty, r.CustomerName.Trim().ToUpperInvariant(), new string(r.CustomerMobile.Where(char.IsDigit).ToArray()), r.CustomerState ?? "");

    private bool Compatible(UninvoicedShipmentDto r) =>
        selected.Count == 0 || selected.ContainsKey(r.ShipmentId) || Key(selected.Values.First()) == Key(r);

    private void Toggle(UninvoicedShipmentDto r, bool on)
    {
        if (on && Compatible(r)) selected[r.ShipmentId] = r;
        else selected.Remove(r.ShipmentId);
        createProblem = null;
    }

    private async Task CreateAsync()
    {
        if (busy || selected.Count == 0) return;
        busy = true;
        createProblem = null;
        try
        {
            var invoice = await Api.CreateInvoiceAsync(new CreateInvoiceRequest(selected.Keys.ToList(), null,
                string.IsNullOrWhiteSpace(customerTaxId) ? null : customerTaxId.Trim(),
                string.IsNullOrWhiteSpace(notes) ? null : notes.Trim(), issueDate), invoiceKey);
            Toasts.Success($"Invoice {invoice.Number} issued.");
            Nav.NavigateTo($"/admin/invoices/{invoice.Id}");
        }
        catch (Exception ex) { createProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    // One key per invoice page visit: a double click or retry cannot issue the same shipments twice.
    private readonly string invoiceKey = Guid.NewGuid().ToString("N");

    private static string City(string value) => value.Split(',')[0];

    public void Dispose() => searchDelay?.Cancel();
}
