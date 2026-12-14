using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Billing;

public partial class InvoiceDetails
{
    [Parameter] public Guid Id { get; set; }

    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private InvoiceDetailsDto? inv;
    private ApiProblem? problem, paymentProblem, voidProblem;
    private bool paymentOpen, voidOpen, busy, canApprove;
    private string kind = "Payment", method = "Cash", reference = "", paymentNotes = "", voidReason = "";
    private decimal amount;
    private DateOnly receivedOn;
    // One key per dialog opening: a retried or double-submitted request is recorded once.
    private Guid requestKey;

    /// <summary>The entry types the caller may record now. Refunds and adjustments need a manager or administrator; the server enforces the same.</summary>
    private List<string> Kinds
    {
        get
        {
            var list = new List<string>();
            if (inv is null) return list;
            if (inv.CanRecordPayment) list.Add("Payment");
            if (inv.CanRefund) list.Add("Refund");
            if (inv.CanRecordPayment && canApprove) list.Add("Adjustment");
            return list;
        }
    }

    private string KindHint => kind switch
    {
        "Refund" => "Money returned to the customer. It increases the balance due.",
        "Adjustment" => "Reduces the balance without money changing hands, for example a goodwill credit or a write-off.",
        _ => $"Money received from the customer. Balance due {PortalText.Money(inv?.Balance ?? 0)}.",
    };

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        canApprove = user.IsInRole("Admin") || user.IsInRole("BranchManager");
    }

    protected override async Task OnParametersSetAsync() => await LoadAsync();

    private async Task LoadAsync()
    {
        try
        {
            inv = await Api.GetInvoiceAsync(Id);
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private void OpenPayment()
    {
        if (inv is null || Kinds.Count == 0) return;
        SetKind(Kinds[0]);
        method = "Cash";
        reference = paymentNotes = "";
        receivedOn = Time.Today;
        requestKey = Guid.NewGuid();
        paymentProblem = null;
        paymentOpen = true;
    }

    private void SetKind(string value)
    {
        kind = value;
        amount = value == "Payment" || value == "Adjustment" ? inv?.Balance ?? 0 : 0;
    }

    private async Task RecordAsync()
    {
        if (busy || inv is null) return;
        busy = true;
        paymentProblem = null;
        try
        {
            inv = await Api.RecordInvoicePaymentAsync(Id, new RecordPaymentRequest(kind, kind == "Adjustment" ? null : method, amount,
                Blank(reference), receivedOn, Blank(paymentNotes), requestKey, inv.RowVersion));
            paymentOpen = false;
            Toasts.Success($"{kind} of {PortalText.Money(amount)} recorded.");
        }
        catch (Exception ex) { paymentProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private void OpenVoid()
    {
        voidReason = "";
        voidProblem = null;
        voidOpen = true;
    }

    private async Task VoidAsync()
    {
        if (busy || inv is null) return;
        busy = true;
        voidProblem = null;
        try
        {
            inv = await Api.VoidInvoiceAsync(Id, new VoidInvoiceRequest(voidReason.Trim(), inv.RowVersion));
            voidOpen = false;
            Toasts.Success($"Invoice {inv.Number} voided.");
        }
        catch (Exception ex) { voidProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string SurchargeNote(InvoiceLineDto l) =>
        string.Join(" + ", new[] { l.FuelSurcharge > 0 ? "fuel" : null, l.CodFee > 0 ? "COD" : null, l.AdditionalCharges > 0 ? "other" : null }.Where(x => x is not null));

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
