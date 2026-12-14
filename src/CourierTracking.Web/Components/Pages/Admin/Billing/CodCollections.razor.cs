using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Billing;

public partial class CodCollections : IDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private const int PageSize = 50;
    private static readonly (string Code, string Label)[] Statuses =
        [("Collected", "With agents"), ("Deposited", "At branch"), ("Remitted", "Remitted"), ("", "All")];

    private CodListDto? data;
    private List<CodCollectionDto> items = [];
    private readonly Dictionary<Guid, CodCollectionDto> selected = [];
    private List<BranchDto> branches = [];
    private ApiProblem? problem, actionProblem;
    private string status = "Collected", search = "", branchId = "", remitReference = "";
    private int page = 1, total;
    private bool loading = true, busy, isAdmin, depositOpen, remitOpen;
    private CancellationTokenSource? searchDelay;

    private decimal SelectedTotal => selected.Values.Sum(c => c.Amount);
    private bool SelectedAre(string value) => selected.Count > 0 && selected.Values.All(c => c.Status == value);
    /// <summary>Only collections the caller can move on: hand-in for managers and admins, payout for admins.</summary>
    private bool Selectable(CodCollectionDto c) => c.Status == "Collected" || (isAdmin && c.Status == "Deposited");

    protected override async Task OnInitializedAsync()
    {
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
            data = await Api.GetCodCollectionsAsync(status == "" ? null : status, string.IsNullOrWhiteSpace(search) ? null : search.Trim(),
                Guid.TryParse(branchId, out var b) ? b : null, page, PageSize);
            items = data.Page.Items;
            total = data.Page.TotalCount;
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private async Task SetStatus(string code)
    {
        status = code;
        await FiltersChanged();
    }

    private async Task SearchChanged()
    {
        searchDelay?.Cancel();
        searchDelay = new CancellationTokenSource();
        var token = searchDelay.Token;
        try { await Task.Delay(300, token); } catch (TaskCanceledException) { return; }
        await FiltersChanged();
    }

    private async Task FiltersChanged()
    {
        page = 1;
        selected.Clear();
        await LoadAsync();
    }

    private async Task GoToPage(int value)
    {
        page = value;
        await LoadAsync();
    }

    private void Select(CodCollectionDto c, bool on)
    {
        if (on && Selectable(c)) selected[c.Id] = c;
        else selected.Remove(c.Id);
    }

    private void SelectPage(bool on)
    {
        foreach (var c in items.Where(Selectable)) Select(c, on);
    }

    private void OpenRemit()
    {
        remitReference = "";
        actionProblem = null;
        remitOpen = true;
    }

    private async Task DepositAsync()
    {
        if (busy || !SelectedAre("Collected")) return;
        busy = true;
        actionProblem = null;
        try
        {
            var result = await Api.DepositCodAsync(new CodDepositRequest(selected.Keys.ToList()));
            depositOpen = false;
            Toasts.Success($"{result.Updated} collection(s) marked as received at the branch.");
            selected.Clear();
            await LoadAsync();
        }
        catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private async Task RemitAsync()
    {
        if (busy || !SelectedAre("Deposited")) return;
        busy = true;
        actionProblem = null;
        try
        {
            var result = await Api.RemitCodAsync(new CodRemitRequest(selected.Keys.ToList(), remitReference.Trim()));
            remitOpen = false;
            Toasts.Success($"Payout recorded for {result.Updated} collection(s).");
            selected.Clear();
            await LoadAsync();
        }
        catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    public void Dispose() => searchDelay?.Cancel();
}
