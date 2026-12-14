using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Pickups
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int DisplayLimit = 200;
    private OperationsQueueDto? queue;
    private List<QueueItemDto> items = [];
    private List<BranchDto> branches = [];
    private List<StaffDto> pickupStaff = [];
    private readonly HashSet<Guid> selected = [];
    private ApiProblem? problem;
    private string search = "", branchId = "", staffId = "";
    private DateTime? scheduledLocal;
    private bool loading = true, busy, isAdmin, isManager, canSchedule;
    private Guid? scheduleBranch;
    private CancellationTokenSource? debounce;

    private bool SelectionEnabled => canSchedule && scheduleBranch is not null;

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        isManager = user.IsInRole("BranchManager");
        canSchedule = isAdmin || isManager;
        scheduledLocal = DefaultSlot();
        if (canSchedule)
        {
            try
            {
                branches = await Api.GetBranchesAsync();
                if (isManager && !isAdmin) scheduleBranch = branches.FirstOrDefault()?.Id;
                await LoadStaffAsync();
            }
            catch (Exception ex) { problem = ApiProblem.From(ex); }
        }
        await LoadAsync();
    }

    /// <summary>Next whole hour, at least an hour ahead, in the business time zone.</summary>
    private DateTime DefaultSlot()
    {
        var local = Time.ToLocal(DateTime.UtcNow).AddHours(1.5);
        return new DateTime(local.Year, local.Month, local.Day, local.Hour, 0, 0);
    }

    private async Task LoadStaffAsync()
    {
        pickupStaff = [];
        staffId = "";
        if (scheduleBranch is { } b)
            pickupStaff = (await Api.GetAssignmentOptionsAsync(b)).Where(x => x.Roles.Contains("Staff") || x.Roles.Contains("BranchManager")).ToList();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            queue = await Api.GetQueueAsync(OperationQueues.Pickups, search.Trim() is { Length: > 0 } s ? s : null, isAdmin && Guid.TryParse(branchId, out var b) ? b : null);
            items = queue.Items;
            selected.IntersectWith(items.Select(i => i.Id));
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private async Task SearchChanged()
    {
        debounce?.Cancel();
        debounce = new CancellationTokenSource();
        var token = debounce.Token;
        try { await Task.Delay(300, token); } catch (TaskCanceledException) { return; }
        await LoadAsync();
    }

    private async Task BranchChanged()
    {
        selected.Clear();
        scheduleBranch = Guid.TryParse(branchId, out var b) ? b : null;
        try { await LoadStaffAsync(); } catch (Exception ex) { problem = ApiProblem.From(ex); }
        await LoadAsync();
    }

    private void Select(Guid id, bool on) { if (on) selected.Add(id); else selected.Remove(id); }
    private void SelectAll(bool on) { if (on) selected.UnionWith(items.Select(i => i.Id)); else selected.Clear(); }

    private async Task ScheduleAsync()
    {
        if (busy || scheduledLocal is not { } local) return;
        busy = true;
        problem = null;
        try
        {
            var result = await Api.SchedulePickupsAsync(new SchedulePickupsRequest(staffId, Time.ToUtc(local), selected.ToList()));
            Toasts.Success($"{result.Updated} pickup{(result.Updated == 1 ? "" : "s")} scheduled.");
            selected.Clear();
            await LoadAsync();
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string City(string city) => city.Split(',')[0];
}
