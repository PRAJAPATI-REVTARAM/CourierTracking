using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Deliveries
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    [SupplyParameterFromQuery(Name = "tab")] public string? Tab { get; set; }

    private static readonly (string Code, string Label)[] Tabs =
    [
        (OperationQueues.Ready, "Ready"), (OperationQueues.Out, "Out for delivery"), (OperationQueues.Failed, "Failed attempts"),
        (OperationQueues.Exceptions, "Exceptions"), (OperationQueues.Returns, "Returns"),
    ];

    private OperationsQueueDto? queue;
    private RunSheetDto? sheet;
    private List<QueueItemDto> items = [];
    private List<BranchDto> branches = [];
    private List<StaffDto> agents = [];
    private readonly HashSet<Guid> selected = [];
    private ApiProblem? problem;
    private string tab = OperationQueues.Ready, search = "", branchId = "", agentId = "", userId = "";
    private bool loading = true, busy, isAdmin, isManager, isAgent, canManage;
    private Guid? runBranch;
    private CancellationTokenSource? debounce;

    private bool CanStartRun => canManage && runBranch is not null && tab is OperationQueues.Ready or OperationQueues.Failed;

    private string TabHint => tab switch
    {
        OperationQueues.Ready => runBranch is null && isAdmin ? "Choose a branch to send shipments out." : "Arrived or dispatched for local delivery, not on a manifest.",
        OperationQueues.Out => "With an agent now. The agent records the outcome from the shipment page.",
        OperationQueues.Failed => "Retry with an agent, or start a return from the shipment page once attempts run out.",
        OperationQueues.Exceptions => "On hold, address issues, damage and investigations. Resolve them from the shipment page.",
        _ => "Being returned to the sender. Hand over at the origin branch.",
    };

    private string EmptyTitle => tab switch
    {
        OperationQueues.Ready => "Nothing waiting to go out",
        OperationQueues.Out => "No shipments out for delivery",
        OperationQueues.Failed => "No failed attempts",
        OperationQueues.Exceptions => "No open exceptions",
        _ => "No returns in progress",
    };

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        isManager = user.IsInRole("BranchManager");
        isAgent = user.IsInRole("DeliveryAgent");
        canManage = isAdmin || isManager;
        userId = PortalClaims.UserId(user);
        if (Tab is not null && Tabs.Any(t => t.Code == Tab)) tab = Tab;

        if (!canManage)
        {
            try { sheet = await Api.GetRunSheetAsync(userId); }
            catch (Exception ex) { problem = ApiProblem.From(ex); }
            loading = false;
            return;
        }
        try
        {
            branches = await Api.GetBranchesAsync();
            if (!isAdmin) runBranch = branches.FirstOrDefault()?.Id;
            await LoadAgentsAsync();
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        await LoadAsync();
    }

    private async Task LoadAgentsAsync()
    {
        agents = [];
        agentId = "";
        if (runBranch is { } b) agents = (await Api.GetAssignmentOptionsAsync(b)).Where(x => x.Roles.Contains("DeliveryAgent")).ToList();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            queue = await Api.GetQueueAsync(tab, search.Trim() is { Length: > 0 } s ? s : null, isAdmin && Guid.TryParse(branchId, out var b) ? b : null);
            items = queue.Items;
            selected.IntersectWith(items.Select(i => i.Id));
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private async Task SwitchTab(string code)
    {
        if (tab == code) return;
        tab = code;
        selected.Clear();
        items = [];
        Nav.NavigateTo($"/admin/deliveries?tab={code}", replace: true);
        await LoadAsync();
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
        runBranch = Guid.TryParse(branchId, out var b) ? b : null;
        try { await LoadAgentsAsync(); } catch (Exception ex) { problem = ApiProblem.From(ex); }
        await LoadAsync();
    }

    private void Select(Guid id, bool on) { if (on) selected.Add(id); else selected.Remove(id); }
    private void SelectAll(bool on)
    {
        if (!on) { selected.Clear(); return; }
        var max = queue?.MaxDeliveryAttempts ?? int.MaxValue;
        selected.UnionWith(items.Where(i => !(i.Status == "DeliveryFailed" && i.DeliveryAttempts >= max)).Select(i => i.Id));
    }

    private async Task StartRunAsync()
    {
        if (busy) return;
        busy = true;
        problem = null;
        try
        {
            var result = await Api.StartRunAsync(new StartRunRequest(agentId, selected.ToList(), ""));
            var agent = agents.FirstOrDefault(a => a.Id == agentId)?.DisplayName ?? "the agent";
            Toasts.Success($"{result.Started} shipment{(result.Started == 1 ? "" : "s")} out for delivery with {agent}." +
                           (result.OtpSent > 0 ? $" Delivery codes sent to {result.OtpSent} recipient{(result.OtpSent == 1 ? "" : "s")}." : ""));
            selected.Clear();
            await LoadAsync();
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string City(string city) => city.Split(',')[0];
}
