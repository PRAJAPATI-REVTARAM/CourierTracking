using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Shared;

public partial class CityPicker : IAsyncDisposable
{
    private const int MaxMatches = 40;

    [Inject] private CityDirectory Directory { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ILogger<CityPicker> Logger { get; set; } = default!;

    [Parameter] public string Label { get; set; } = "City";
    [Parameter] public Guid? CityId { get; set; }
    [Parameter] public EventCallback<Guid?> CityIdChanged { get; set; }
    [Parameter] public bool Required { get; set; } = true;
    [Parameter] public bool Disabled { get; set; }
    [Parameter] public string Placeholder { get; set; } = "Search city, state or PIN code";

    private readonly string inputId = "city-" + Guid.NewGuid().ToString("N")[..8];
    private string listId => inputId + "-list";
    private string hintId => inputId + "-hint";
    private string OptionId(int i) => $"{inputId}-opt-{i}";

    private ElementReference container, input;
    private List<CityDto> cities = [];
    private List<CityDto> matches = [];
    private string text = "";
    private string status = "";
    private bool open, loadFailed, keysAttached;
    private int active = -1, scrolledTo = -1;
    private Guid? shownFor;
    private Dismisser? dismisser;
    private DotNetObjectReference<CityPicker>? self;

    protected override async Task OnInitializedAsync()
    {
        try { cities = await Directory.AllAsync(); }
        catch (Exception ex)
        {
            loadFailed = true;
            Logger.LogWarning(ex, "Loading cities failed");
        }
    }

    protected override void OnParametersSet()
    {
        // Show the selected city's name unless the user is typing.
        if (!open && shownFor != CityId) ShowSelected();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!keysAttached && !loadFailed)
        {
            keysAttached = true;
            self = DotNetObjectReference.Create(this);
            dismisser = new Dismisser(JS, _ => InvokeAsync(() => CloseAsync(revert: true)));
            await JS.InvokeVoidAsync("ctPortal.combobox", input, self);
        }
        // Keep the highlighted option visible while moving through a long list with the keyboard.
        if (open && active >= 0 && active != scrolledTo)
        {
            scrolledTo = active;
            await JS.InvokeVoidAsync("ctPortal.scrollIntoView", OptionId(active));
        }
        if (!open) scrolledTo = -1;
    }

    private void ShowSelected()
    {
        shownFor = CityId;
        var selected = CityId is Guid id ? cities.FirstOrDefault(c => c.Id == id) : null;
        text = selected is null ? "" : CityDirectory.Label(selected);
    }

    private async Task OnFocus()
    {
        if (open || Disabled) return;
        await OpenAsync(filter: "");
    }

    private async Task OnInput(ChangeEventArgs e)
    {
        text = e.Value?.ToString() ?? "";
        await OpenAsync(text);
    }

    private async Task OpenAsync(string filter)
    {
        matches = CityDirectory.Search(cities, filter, MaxMatches);
        active = filter.Length == 0 && CityId is Guid id ? matches.FindIndex(c => c.Id == id) : matches.Count > 0 ? 0 : -1;
        status = matches.Count == 0 ? "No matching cities." : $"{matches.Count}{(matches.Count == MaxMatches ? " or more" : "")} {(matches.Count == 1 ? "city" : "cities")} found.";
        if (!open)
        {
            open = true;
            if (dismisser is not null) await dismisser.OpenAsync(container);
        }
    }

    private async Task CloseAsync(bool revert)
    {
        if (!open) return;
        open = false;
        active = -1;
        if (dismisser is not null) await dismisser.CloseAsync();
        if (revert)
        {
            // Clearing the text and leaving the field clears an optional city; otherwise the last choice stays.
            if (text.Trim().Length == 0 && CityId is not null && !Required) await CityIdChanged.InvokeAsync(null);
            ShowSelected();
        }
        StateHasChanged();
    }

    private async Task Pick(CityDto city)
    {
        text = CityDirectory.Label(city);
        shownFor = city.Id;
        await CloseAsync(revert: false);
        status = $"{city.Name} selected.";
        if (city.Id != CityId) await CityIdChanged.InvokeAsync(city.Id);
    }

    private async Task Clear()
    {
        text = "";
        shownFor = null;
        await CityIdChanged.InvokeAsync(null);
        await input.FocusAsync();
    }

    /// <summary>Keys the browser would otherwise act on (arrows scroll, Enter submits the form); see ctPortal.combobox.</summary>
    [JSInvokable]
    public Task Key(string key) => InvokeAsync(async () =>
    {
        switch (key)
        {
            case "ArrowDown" or "ArrowUp" when !open:
                await OpenAsync(filter: CityId is null ? text : "");
                break;
            case "ArrowDown" when matches.Count > 0:
                active = (active + 1) % matches.Count;
                break;
            case "ArrowUp" when matches.Count > 0:
                active = active <= 0 ? matches.Count - 1 : active - 1;
                break;
            case "Home" when open && matches.Count > 0:
                active = 0;
                break;
            case "End" when open && matches.Count > 0:
                active = matches.Count - 1;
                break;
            case "Enter" when open && active >= 0 && active < matches.Count:
                await Pick(matches[active]);
                break;
            case "Escape" or "Tab":
                await CloseAsync(revert: true);
                break;
        }
        StateHasChanged();
    });

    public async ValueTask DisposeAsync()
    {
        if (dismisser is not null) await dismisser.DisposeAsync();
        self?.Dispose();
    }
}
