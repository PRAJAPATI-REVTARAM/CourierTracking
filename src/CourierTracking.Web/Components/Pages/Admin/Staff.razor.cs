using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Staff
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "branchId")] public Guid? BranchQuery { get; set; }

    private List<StaffDto>? staff;
    private List<BranchDto> branches = [];
    private ApiProblem? problem, formProblem, resetProblem;
    private bool isAdmin, formOpen, resetOpen, lockOpen, saving;
    private string search = "", role = "", branchId = "", userId = "", newPassword = "";
    private StaffDto? editing, target;
    private StaffForm form = new();
    private CancellationTokenSource? searchDelay;

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        userId = PortalClaims.UserId(user);
        branchId = BranchQuery?.ToString() ?? "";
        try { branches = await Api.GetBranchesAsync(); } catch (Exception) { branches = []; }
        await LoadAsync();
    }

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new();
        try { await Task.Delay(300, searchDelay.Token); } catch (TaskCanceledException) { return; }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        try
        {
            staff = await Api.GetStaffAsync(search.Trim().Length == 0 ? null : search.Trim(), role == "" ? null : role, Guid.TryParse(branchId, out var b) ? b : null);
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); staff ??= []; }
    }

    private void OpenCreate() { editing = null; form = new() { Password = StrongPassword() }; formProblem = null; formOpen = true; }

    private void OpenEdit(StaffDto u)
    {
        editing = u;
        form = new StaffForm { Name = u.DisplayName, Email = u.Email, Role = u.Roles.FirstOrDefault(StaffRoles.Assignable.Contains) ?? StaffRoles.Staff, BranchId = u.BranchId?.ToString() ?? "" };
        formProblem = null;
        formOpen = true;
    }

    private async Task SaveAsync()
    {
        if (!Guid.TryParse(form.BranchId, out var branch))
        {
            formProblem = new(null, "Some fields need attention.", new Dictionary<string, string[]> { ["BranchId"] = ["Select a branch."] });
            return;
        }
        saving = true;
        formProblem = null;
        try
        {
            if (editing is null)
            {
                await Api.CreateStaffAsync(new CreateStaffRequest(form.Name.Trim(), form.Email.Trim(), form.Password, form.Role, branch));
                Toasts.Success($"Account created for {form.Name.Trim()}.");
            }
            else
            {
                await Api.UpdateStaffAsync(editing.Id, new UpdateStaffRequest(form.Name.Trim(), form.Role, branch));
                Toasts.Success($"{form.Name.Trim()} updated.");
            }
            formOpen = false;
            await LoadAsync();
        }
        catch (Exception ex) { formProblem = ApiProblem.From(ex); }
        finally { saving = false; }
    }

    private void OpenReset(StaffDto u) { target = u; newPassword = StrongPassword(); resetProblem = null; resetOpen = true; }

    private async Task ResetAsync()
    {
        if (target is null) return;
        saving = true;
        resetProblem = null;
        try
        {
            await Api.ResetStaffPasswordAsync(target.Id, new ResetStaffPasswordRequest(newPassword));
            resetOpen = false;
            Toasts.Success($"Password reset for {target.DisplayName}.");
        }
        catch (Exception ex) { resetProblem = ApiProblem.From(ex); }
        finally { saving = false; }
    }

    private void AskLock(StaffDto u) { target = u; lockOpen = true; }

    private bool mfaResetOpen;
    private void AskMfaReset(StaffDto u) { target = u; mfaResetOpen = true; }

    private async Task MfaResetAsync()
    {
        if (target is null) return;
        saving = true;
        try
        {
            await Api.ResetStaffMfaAsync(target.Id);
            Toasts.Success($"Two-step verification reset for {target.DisplayName}.");
            await LoadAsync();
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { saving = false; mfaResetOpen = false; }
    }

    private async Task LockAsync()
    {
        if (target is null) return;
        saving = true;
        try
        {
            await Api.SetStaffLockAsync(target.Id, new SetStaffLockRequest(!target.IsLocked));
            Toasts.Success($"{target.DisplayName} {(target.IsLocked ? "unlocked" : "locked")}.");
            await LoadAsync();
        }
        catch (Exception ex) { Toasts.Error(ApiProblem.From(ex).Message); }
        finally { saving = false; lockOpen = false; }
    }

    /// <summary>16 random characters from each required class, generated with a cryptographic RNG.</summary>
    private static string StrongPassword()
    {
        const string upper = "ABCDEFGHJKLMNPQRSTUVWXYZ", lower = "abcdefghijkmnpqrstuvwxyz", digits = "23456789", symbols = "!@#$%*-_+=?";
        var all = upper + lower + digits + symbols;
        var chars = new List<char>
        {
            upper[System.Security.Cryptography.RandomNumberGenerator.GetInt32(upper.Length)],
            lower[System.Security.Cryptography.RandomNumberGenerator.GetInt32(lower.Length)],
            digits[System.Security.Cryptography.RandomNumberGenerator.GetInt32(digits.Length)],
            symbols[System.Security.Cryptography.RandomNumberGenerator.GetInt32(symbols.Length)],
        };
        while (chars.Count < 16) chars.Add(all[System.Security.Cryptography.RandomNumberGenerator.GetInt32(all.Length)]);
        return new string(chars.OrderBy(_ => System.Security.Cryptography.RandomNumberGenerator.GetInt32(int.MaxValue)).ToArray());
    }

    private sealed class StaffForm
    {
        public string Name { get; set; } = "";
        public string Email { get; set; } = "";
        public string Password { get; set; } = "";
        public string Role { get; set; } = StaffRoles.Staff;
        public string BranchId { get; set; } = "";
    }
}
