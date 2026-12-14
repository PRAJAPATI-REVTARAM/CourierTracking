using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Branches
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;

    private List<BranchDto>? branches;
    private ApiProblem? problem, formProblem;
    private bool isAdmin, formOpen, toggleOpen, saving;
    private string search = "", typeFilter = "", activeFilter = "";
    private BranchDto? editing, toggling;
    private BranchForm form = new();

    private IEnumerable<BranchDto> Filtered => (branches ?? [])
        .Where(b => search.Trim().Length == 0 || $"{b.Code} {b.Name} {b.City}".Contains(search.Trim(), StringComparison.OrdinalIgnoreCase))
        .Where(b => typeFilter == "" || b.Type == typeFilter)
        .Where(b => activeFilter == "" || b.IsActive == (activeFilter == "active"));

    protected override async Task OnInitializedAsync()
    {
        isAdmin = (await AuthState.GetAuthenticationStateAsync()).User.IsInRole("Admin");
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try { branches = await Api.GetBranchesAsync(); problem = null; }
        catch (Exception ex) { problem = ApiProblem.From(ex); branches ??= []; }
    }

    private void OpenCreate() { editing = null; form = new(); formProblem = null; formOpen = true; }

    private void OpenEdit(BranchDto b)
    {
        editing = b;
        form = new BranchForm { Code = b.Code, Name = b.Name, Type = b.Type, CityId = b.CityId, Address = b.Address, PostalCode = b.PostalCode, ContactNumber = b.ContactNumber, OperatingHours = b.OperatingHours };
        formProblem = null;
        formOpen = true;
    }

    private async Task SaveAsync()
    {
        if (form.CityId is null) { formProblem = new(null, "Some fields need attention.", new Dictionary<string, string[]> { ["CityId"] = ["Select the city."] }); return; }
        saving = true;
        formProblem = null;
        try
        {
            if (editing is null)
            {
                var created = await Api.CreateBranchAsync(new CreateBranchRequest(form.Code.Trim(), form.Name.Trim(), form.CityId.Value, form.Address.Trim(), form.Type, Blank(form.PostalCode), Blank(form.ContactNumber), Blank(form.OperatingHours)));
                Toasts.Success($"Branch {created.Code} created.");
            }
            else
            {
                await Api.UpdateBranchAsync(editing.Id, new UpdateBranchRequest(form.Name.Trim(), form.Type, form.CityId.Value, form.Address.Trim(), Blank(form.PostalCode), Blank(form.ContactNumber), Blank(form.OperatingHours)));
                Toasts.Success($"Branch {editing.Code} updated.");
            }
            formOpen = false;
            await LoadAsync();
        }
        catch (Exception ex) { formProblem = ApiProblem.From(ex); }
        finally { saving = false; }
    }

    private void AskToggle(BranchDto b) { toggling = b; toggleOpen = true; }

    private async Task ToggleAsync()
    {
        if (toggling is null) return;
        saving = true;
        try
        {
            await Api.SetBranchActiveAsync(toggling.Id, !toggling.IsActive);
            Toasts.Success($"{toggling.Code} {(toggling.IsActive ? "deactivated" : "activated")}.");
            await LoadAsync();
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { saving = false; toggleOpen = false; }
    }

    private static string? Blank(string? v) => string.IsNullOrWhiteSpace(v) ? null : v.Trim();

    private sealed class BranchForm
    {
        public string Code { get; set; } = "";
        public string Name { get; set; } = "";
        public string Type { get; set; } = nameof(BranchType.Branch);
        public Guid? CityId { get; set; }
        public string Address { get; set; } = "";
        public string? PostalCode { get; set; }
        public string? ContactNumber { get; set; }
        public string? OperatingHours { get; set; }
    }
}
