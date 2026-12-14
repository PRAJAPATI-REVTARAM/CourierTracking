using CourierTracking.Application.Features.Shipments;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class ShipmentForm
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    [Parameter] public Guid? Id { get; set; }
    [SupplyParameterFromQuery(Name = "from")] public Guid? DuplicateFrom { get; set; }
    [SupplyParameterFromQuery(Name = "customer")] public Guid? CustomerQuery { get; set; }

    private static readonly string[] Steps = ["Booking", "Sender", "Receiver", "Package", "Payment & review"];
    private static readonly ShipmentFormValidator Validator = new();
    private FormModel m = new();
    private ShipmentDetailsDto? original;
    private string? duplicateOf;
    private List<BranchDto> branches = [];
    private ApiProblem? problem, loadProblem;
    private bool ready, saving, isAdmin;
    private int step;
    // Phase 11: the customer account, and the one the shipment had when the form opened (an edit only sends a change).
    private CustomerLookupDto? customer;
    private Guid? initialCustomerId;
    private string? customerNote;

    private bool IsEdit => Id is not null;
    private string Heading => IsEdit ? "Edit shipment" : duplicateOf is not null ? "Duplicate shipment" : "New shipment";
    private IReadOnlyList<(string, string?)> Crumbs => IsEdit && original is not null
        ? [("Shipments", "/admin/shipments"), (original.TrackingNumber, $"/admin/shipment/{Id}"), ("Edit", null)]
        : [("Shipments", "/admin/shipments"), (Heading, null)];
    private string TodayText => DateOnly.FromDateTime(Time.ToLocal(DateTime.UtcNow)).ToString("yyyy-MM-dd");

    private decimal? Volumetric => m.LengthCm > 0 && m.WidthCm > 0 && m.HeightCm > 0 && m.Count > 0
        ? WeightRules.Standard.Volumetric(m.LengthCm.Value, m.WidthCm.Value, m.HeightCm.Value, m.Count) : null;
    private decimal Chargeable => m.ActualWeightKg > 0 ? WeightRules.Standard.Chargeable(m.ActualWeightKg, Volumetric ?? 0) : 0;

    protected override async Task OnParametersSetAsync()
    {
        ready = false;
        loadProblem = problem = null;
        step = 0;
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        try
        {
            if (isAdmin && !IsEdit) branches = await Api.GetBranchesAsync();
            m = new FormModel();
            duplicateOf = null;
            customer = null;
            initialCustomerId = null;
            customerNote = null;
            if (Id is { } id)
            {
                original = await Api.GetShipmentAsync(id);
                m = FormModel.From(original);
                customer = await AccountAsync(original.Customer);
                initialCustomerId = original.Customer?.Id;
            }
            else if (DuplicateFrom is { } source)
            {
                var copy = await Api.GetShipmentAsync(source);
                m = FormModel.From(copy);
                m.ExpectedDeliveryDate = null;
                m.ReferenceNumber = null;
                m.RowVersion = null;
                duplicateOf = copy.TrackingNumber;
                customer = await AccountAsync(copy.Customer);
            }
            else if (CustomerQuery is { } accountId)
            {
                // "New booking" from a customer's page.
                var details = await Api.GetCustomerAsync(accountId);
                var match = (await Api.LookupCustomersAsync(details.Code, 10)).FirstOrDefault(c => c.Id == accountId);
                if (match is not null) Prefill(match);
            }
            ready = true;
        }
        catch (Exception ex) { loadProblem = ApiProblem.From(ex); }
    }

    /// <summary>The picker entry for a linked account (with its credit position), or a plain entry when the lookup does not offer it.</summary>
    private async Task<CustomerLookupDto?> AccountAsync(CustomerSummaryDto? summary)
    {
        if (summary is null) return null;
        try
        {
            var match = (await Api.LookupCustomersAsync(summary.Code, 10)).FirstOrDefault(c => c.Id == summary.Id);
            if (match is not null) return match;
        }
        catch (Exception) { /* fall back to the summary below */ }
        return new CustomerLookupDto(summary.Id, summary.Code, summary.Name, "", null, "", summary.Status, null, false, null, null, null, null);
    }

    private async Task CustomerChangedAsync(CustomerLookupDto? value)
    {
        customer = value;
        customerNote = null;
        if (value is not null && !IsEdit) Prefill(value);
        if (step == Steps.Length - 1) await RefreshQuoteAsync();
    }

    /// <summary>New bookings take the sender and origin city from the account's default address.</summary>
    private void Prefill(CustomerLookupDto value)
    {
        customer = value;
        if (value.DefaultSender is { } sender)
        {
            m.Sender = ContactModel.From(sender);
            if (value.DefaultCityId is { } city) m.OriginCityId = city;
            customerNote = $"Sender and origin filled from {value.Name}'s default address. You can change them for this booking.";
        }
        else customerNote = $"{value.Name} has no saved address: enter the sender details.";
    }

    /// <summary>What the request says about the account: on create, the account or none; on edit, only a change (Guid.Empty removes it).</summary>
    private Guid? CustomerForRequest => !IsEdit ? customer?.Id
        : customer?.Id == initialCustomerId ? null
        : customer?.Id ?? Guid.Empty;

    private async Task ReloadLatest()
    {
        if (Id is null) return;
        try
        {
            original = await Api.GetShipmentAsync(Id.Value);
            m = FormModel.From(original);
            customer = await AccountAsync(original.Customer);
            initialCustomerId = original.Customer?.Id;
            problem = null;
            step = 0;
            Toasts.Info("Loaded the latest saved version. Re-apply your changes.");
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    // ---- step validation: the same FluentValidation rules the API runs
    private static int StepOf(string field) =>
        field.StartsWith("Sender", StringComparison.OrdinalIgnoreCase) ? 1 :
        field.StartsWith("Receiver", StringComparison.OrdinalIgnoreCase) ? 2 :
        field.StartsWith("Package", StringComparison.OrdinalIgnoreCase) ? 3 :
        field is "PaymentMode" or "CodAmount" ? 4 : 0;

    private bool StepHasErrors(int index) => problem?.Errors.Keys.Any(k => StepOf(k) == index) == true;
    private string StepCss(int index) => (index == step ? "current " : index < step ? "done " : "") + (StepHasErrors(index) ? "has-error" : "");

    private ApiProblem? Validate(int? onlyStep)
    {
        var result = Validator.Validate(m.ToRequest());
        var errors = result.Errors
            .Where(e => onlyStep is null || StepOf(e.PropertyName) == onlyStep)
            .GroupBy(e => e.PropertyName)
            .ToDictionary(g => g.Key, g => g.Select(e => e.ErrorMessage).ToArray(), StringComparer.OrdinalIgnoreCase);
        if (m.ExpectedDeliveryDate is { } date && date < DateOnly.FromDateTime(Time.ToLocal(DateTime.UtcNow)) && (onlyStep is null or 0)
            && (!IsEdit || date != original?.ExpectedDeliveryDate))
            errors["ExpectedDeliveryDate"] = ["The expected delivery date cannot be in the past."];
        return errors.Count == 0 ? null : new ApiProblem(System.Net.HttpStatusCode.BadRequest, "Some fields need attention.", errors);
    }

    private async Task GoTo(int index)
    {
        // Moving forward checks the current step; moving back never blocks.
        if (index > step && Validate(step) is { } p) { problem = p; return; }
        problem = null;
        step = index;
        if (step == Steps.Length - 1) await RefreshQuoteAsync();
    }

    private void Back() { if (step > 0) { step--; problem = null; } }

    private async Task Next()
    {
        if (step < Steps.Length - 1) { await GoTo(step + 1); return; }
        if (Validate(null) is { } all)
        {
            problem = all;
            step = all.Errors.Keys.Select(StepOf).Min();
            return;
        }
        await SaveAsync();
    }

    private async Task SaveAsync()
    {
        if (saving) return;
        saving = true;
        problem = null;
        try
        {
            if (Id is { } id)
            {
                await Api.UpdateShipmentAsync(id, m.ToRequest() with { CustomerId = CustomerForRequest });
                Toasts.Success($"{original?.TrackingNumber} updated.");
                Nav.NavigateTo($"/admin/shipment/{id}");
            }
            else
            {
                var created = await Api.CreateShipmentAsync(m.ToRequest() with { CustomerId = CustomerForRequest }, bookingKey);
                Toasts.Success($"Shipment booked. Tracking number {created.TrackingNumber}.");
                Nav.NavigateTo($"/admin/shipment/{created.Id}?created=1");
            }
        }
        catch (Exception ex)
        {
            problem = ApiProblem.From(ex);
            if (problem.Errors.Count > 0) step = problem.Errors.Keys.Select(StepOf).Min();
        }
        finally { saving = false; }
    }

    // One key per booking form: a double submit or a retry after a timeout returns the first booking instead of a second one.
    private readonly string bookingKey = Guid.NewGuid().ToString("N");

    private async Task SetPayment(string mode)
    {
        m.PaymentMode = mode;
        if (mode != "CashOnDelivery") m.CodAmount = 0;
        await RefreshQuoteAsync();
    }

    private QuoteDto? quote;
    private bool quoting;
    private string? quoteError;

    /// <summary>An estimate from the current rate card and settings. The server prices the booking again when it is saved.</summary>
    private async Task RefreshQuoteAsync()
    {
        quote = null;
        quoteError = null;
        if (m.OriginCityId is not Guid origin || m.DestinationCityId is not Guid destination || m.ActualWeightKg <= 0 || m.Count < 1) return;
        quoting = true;
        try
        {
            quote = await Api.QuoteAsync(new QuoteRequest(origin, destination, m.ServiceType, m.PaymentMode, m.CodAmount, m.ActualWeightKg,
                m.LengthCm, m.WidthCm, m.HeightCm, m.Count, customer?.Id));
        }
        catch (Exception ex) { quoteError = ApiProblem.From(ex).Message; }
        finally { quoting = false; }
    }

    private static string Display(string? value) => string.IsNullOrWhiteSpace(value) ? "—" : value;

    public sealed class ContactModel
    {
        public string Name { get; set; } = "";
        public string? Company { get; set; }
        public string Mobile { get; set; } = "";
        public string? Email { get; set; }
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public string PostalCode { get; set; } = "";
        public ContactDto ToDto() => new(Name.Trim(), Blank(Company), Mobile.Trim(), Blank(Email), AddressLine1.Trim(), Blank(AddressLine2), PostalCode.Trim());
        public static ContactModel From(ContactDto c) => new()
        { Name = c.Name, Company = c.Company, Mobile = c.Mobile, Email = c.Email, AddressLine1 = c.AddressLine1, AddressLine2 = c.AddressLine2, PostalCode = c.PostalCode };
    }

    private sealed class FormModel
    {
        public string ShipmentType { get; set; } = nameof(CourierTracking.Domain.ShipmentType.Parcel);
        public string ServiceType { get; set; } = nameof(CourierTracking.Domain.ServiceType.Standard);
        public string TransportMode { get; set; } = nameof(CourierTracking.Domain.TransportMode.Surface);
        public string? ReferenceNumber { get; set; }
        public DateOnly? ExpectedDeliveryDate { get; set; }
        public string BranchId { get; set; } = "";
        public Guid? OriginCityId { get; set; }
        public Guid? DestinationCityId { get; set; }
        public ContactModel Sender { get; set; } = new();
        public ContactModel Receiver { get; set; } = new();
        public string PackageType { get; set; } = nameof(CourierTracking.Domain.PackageType.Box);
        public string? Description { get; set; }
        public int Count { get; set; } = 1;
        public decimal ActualWeightKg { get; set; } = 0.5m;
        public decimal? LengthCm { get; set; }
        public decimal? WidthCm { get; set; }
        public decimal? HeightCm { get; set; }
        public decimal DeclaredValue { get; set; }
        public bool IsFragile { get; set; }
        public string? SpecialInstructions { get; set; }
        public string PaymentMode { get; set; } = nameof(CourierTracking.Domain.PaymentMode.Prepaid);
        public decimal CodAmount { get; set; }
        public string? RowVersion { get; set; }

        public ShipmentFormRequest ToRequest() => new(
            ShipmentType, ServiceType, TransportMode, Blank(ReferenceNumber), ExpectedDeliveryDate,
            Guid.TryParse(BranchId, out var b) ? b : null, OriginCityId ?? Guid.Empty, DestinationCityId ?? Guid.Empty,
            Sender.ToDto(), Receiver.ToDto(),
            new PackageDto(PackageType, Blank(Description), Count, ActualWeightKg, LengthCm, WidthCm, HeightCm, DeclaredValue, IsFragile, Blank(SpecialInstructions)),
            PaymentMode, PaymentMode == nameof(CourierTracking.Domain.PaymentMode.CashOnDelivery) ? CodAmount : 0, RowVersion);

        public static FormModel From(ShipmentDetailsDto d) => new()
        {
            ShipmentType = d.ShipmentType, ServiceType = d.ServiceType, TransportMode = d.TransportMode,
            ReferenceNumber = d.ReferenceNumber, ExpectedDeliveryDate = d.ExpectedDeliveryDate, BranchId = d.BranchId?.ToString() ?? "",
            OriginCityId = d.OriginCityId, DestinationCityId = d.DestinationCityId,
            Sender = ContactModel.From(d.Sender), Receiver = ContactModel.From(d.Receiver),
            PackageType = d.Package.PackageType, Description = d.Package.Description, Count = d.Package.Count, ActualWeightKg = d.Package.ActualWeightKg,
            LengthCm = d.Package.LengthCm, WidthCm = d.Package.WidthCm, HeightCm = d.Package.HeightCm, DeclaredValue = d.Package.DeclaredValue,
            IsFragile = d.Package.IsFragile, SpecialInstructions = d.Package.SpecialInstructions,
            PaymentMode = d.PaymentMode, CodAmount = d.CodAmount, RowVersion = d.RowVersion,
        };
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
