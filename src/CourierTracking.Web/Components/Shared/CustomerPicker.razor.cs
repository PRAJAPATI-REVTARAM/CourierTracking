using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Shared;

public partial class CustomerPicker : IAsyncDisposable
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public string Label { get; set; } = "Customer account";
    [Parameter] public CustomerLookupDto? Selected { get; set; }
    [Parameter] public EventCallback<CustomerLookupDto?> SelectedChanged { get; set; }
    [Parameter] public bool Disabled { get; set; }

    private readonly string inputId = "cust-" + Guid.NewGuid().ToString("N")[..8];
    private string listId => inputId + "-list";
    private string hintId => inputId + "-hint";
    private string OptionId(int i) => $"{inputId}-opt-{i}";

    private ElementReference container, input;
    private List<CustomerLookupDto> matches = [];
    private string text = "", status = "";
    private string? problem;
    private bool open, searching, keysAttached;
    private int active = -1;
    private CancellationTokenSource? pending;
    private Dismisser? dismisser;
    private DotNetObjectReference<CustomerPicker>? self;

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        // The input only exists while nothing is selected, so (re)attach the key handler whenever it appears.
        if (Selected is null && !keysAttached && !Disabled)
        {
            keysAttached = true;
            self ??= DotNetObjectReference.Create(this);
            dismisser ??= new Dismisser(JS, _ => InvokeAsync(CloseAsync));
            await JS.InvokeVoidAsync("ctPortal.combobox", input, self);
        }
        if (Selected is not null) keysAttached = false;
    }

    private Task OnFocus() => open ? Task.CompletedTask : SearchAsync(text, immediate: true);

    private Task OnInput(ChangeEventArgs e)
    {
        text = e.Value?.ToString() ?? "";
        return SearchAsync(text, immediate: false);
    }

    private async Task SearchAsync(string term, bool immediate)
    {
        pending?.Cancel();
        pending = new CancellationTokenSource();
        var token = pending.Token;
        if (!open)
        {
            open = true;
            if (dismisser is not null) await dismisser.OpenAsync(container);
        }
        searching = true;
        try
        {
            if (!immediate) await Task.Delay(250, token);
            var found = await Api.LookupCustomersAsync(string.IsNullOrWhiteSpace(term) ? null : term.Trim(), 10, token);
            if (token.IsCancellationRequested) return;
            matches = found;
            active = matches.Count > 0 ? 0 : -1;
            problem = null;
            status = matches.Count == 0 ? "No matching accounts." : $"{matches.Count} account{(matches.Count == 1 ? "" : "s")} found.";
        }
        catch (TaskCanceledException) { return; }
        catch (OperationCanceledException) { return; }
        catch (Exception ex) { problem = ApiProblem.From(ex).Message; matches = []; }
        finally { if (!token.IsCancellationRequested) searching = false; }
        StateHasChanged();
    }

    private async Task CloseAsync()
    {
        pending?.Cancel();
        if (!open) return;
        open = false;
        active = -1;
        if (dismisser is not null) await dismisser.CloseAsync();
        StateHasChanged();
    }

    private async Task PickAsync(CustomerLookupDto customer)
    {
        await CloseAsync();
        text = "";
        status = $"{customer.Name} selected.";
        await SelectedChanged.InvokeAsync(customer);
    }

    private async Task ClearAsync()
    {
        status = "Customer removed. The booking is for a walk-in customer.";
        await SelectedChanged.InvokeAsync(null);
    }

    [JSInvokable]
    public Task Key(string key) => InvokeAsync(async () =>
    {
        switch (key)
        {
            case "ArrowDown" or "ArrowUp" when !open:
                await SearchAsync(text, immediate: true);
                break;
            case "ArrowDown" when matches.Count > 0:
                active = (active + 1) % matches.Count;
                break;
            case "ArrowUp" when matches.Count > 0:
                active = active <= 0 ? matches.Count - 1 : active - 1;
                break;
            case "Enter" when open && active >= 0 && active < matches.Count:
                await PickAsync(matches[active]);
                break;
            case "Escape" or "Tab":
                await CloseAsync();
                break;
        }
        StateHasChanged();
    });

    public async ValueTask DisposeAsync()
    {
        pending?.Cancel();
        if (dismisser is not null) await dismisser.DisposeAsync();
        self?.Dispose();
    }
}
