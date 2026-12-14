using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Customers;

public partial class CustomerForm
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;

    [Parameter] public Guid? Id { get; set; }

    private static readonly (string Code, string Label, string Hint)[] Types =
    [
        (CustomerTypes.Business, "Business", "A company or shop, with a contact person and usually a GSTIN"),
        (CustomerTypes.Individual, "Individual", "A person who books regularly"),
    ];

    private readonly Model m = new();
    private readonly AddressModel a = new();
    private CustomerDetailsDto? original;
    private List<BranchDto> branches = [];
    private ApiProblem? problem, loadProblem;
    private bool ready, saving, isAdmin;
    // One key per form: a double submit returns the first account instead of opening a second one.
    private readonly string createKey = Guid.NewGuid().ToString("N");

    private bool IsEdit => Id is not null;
    private string Heading => IsEdit ? "Edit customer" : "New customer";
    private IReadOnlyList<(string, string?)> Crumbs => IsEdit && original is not null
        ? [("Customers", "/admin/customers"), (original.Name, $"/admin/customers/{Id}"), ("Edit", null)]
        : [("Customers", "/admin/customers"), (Heading, null)];

    protected override async Task OnParametersSetAsync()
    {
        ready = false;
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        try
        {
            if (isAdmin) branches = (await Api.GetBranchesAsync()).Where(b => b.IsActive).ToList();
            if (Id is { } id)
            {
                original = await Api.GetCustomerAsync(id);
                (m.Type, m.Name, m.ContactPerson, m.Mobile, m.Email, m.TaxId, m.Notes, m.HomeBranchId) =
                    (original.Type, original.Name, original.ContactPerson, original.Mobile, original.Email, original.TaxId, original.Notes, original.HomeBranchId?.ToString() ?? "");
                // An administrator editing an account of a branch that is now inactive still sees it in the list.
                if (original.HomeBranchId is { } home && branches.All(b => b.Id != home) && original.HomeBranchName is { } name)
                    branches.Add(new BranchDto(home, "—", name + " (inactive)", "", "", false, 0));
            }
            ready = true;
        }
        catch (Exception ex) { loadProblem = ApiProblem.From(ex); }
    }

    private async Task SaveAsync()
    {
        if (saving) return;
        problem = null;
        if (string.IsNullOrWhiteSpace(m.Name) || string.IsNullOrWhiteSpace(m.Mobile))
        {
            problem = new ApiProblem(System.Net.HttpStatusCode.BadRequest, "Enter the name and mobile number.", new Dictionary<string, string[]>());
            return;
        }
        var hasAddress = !IsEdit && (!string.IsNullOrWhiteSpace(a.AddressLine1) || a.CityId is not null || !string.IsNullOrWhiteSpace(a.PostalCode));
        if (hasAddress && (string.IsNullOrWhiteSpace(a.AddressLine1) || a.CityId is null || string.IsNullOrWhiteSpace(a.PostalCode)))
        {
            problem = new ApiProblem(System.Net.HttpStatusCode.BadRequest, "Complete the address (line 1, city and postal code) or leave it empty.", new Dictionary<string, string[]>());
            return;
        }
        saving = true;
        try
        {
            var request = new CustomerFormRequest(m.Type, m.Name, m.Type == CustomerTypes.Business ? Blank(m.ContactPerson) : null, m.Mobile, Blank(m.Email),
                Blank(m.TaxId), Blank(m.Notes), Guid.TryParse(m.HomeBranchId, out var b) ? b : null,
                hasAddress ? new CustomerAddressRequest("Default", null, null, a.AddressLine1, Blank(a.AddressLine2), a.CityId!.Value, a.PostalCode, true) : null);
            if (Id is { } id)
            {
                // Non-administrators cannot move accounts; sending the current branch keeps it.
                await Api.UpdateCustomerAsync(id, request with { RowVersion = original!.RowVersion, HomeBranchId = isAdmin ? request.HomeBranchId : original.HomeBranchId });
                Toasts.Success($"{m.Name.Trim()} updated.");
                Nav.NavigateTo($"/admin/customers/{id}");
            }
            else
            {
                var created = await Api.CreateCustomerAsync(request, createKey);
                Toasts.Success($"Account {created.Code} opened for {created.Name}.");
                Nav.NavigateTo($"/admin/customers/{created.Id}");
            }
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { saving = false; }
    }

    private static string? Blank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private sealed class Model
    {
        public string Type { get; set; } = CustomerTypes.Business;
        public string Name { get; set; } = "";
        public string? ContactPerson { get; set; }
        public string Mobile { get; set; } = "";
        public string? Email { get; set; }
        public string? TaxId { get; set; }
        public string? Notes { get; set; }
        public string HomeBranchId { get; set; } = "";
    }

    private sealed class AddressModel
    {
        public string AddressLine1 { get; set; } = "";
        public string? AddressLine2 { get; set; }
        public Guid? CityId { get; set; }
        public string PostalCode { get; set; } = "";
    }
}
