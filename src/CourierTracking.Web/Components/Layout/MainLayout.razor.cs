using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Layout;

public partial class MainLayout : IAsyncDisposable
{
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private ILogger<MainLayout> Logger { get; set; } = default!;

    [CascadingParameter(Name = "InitialTheme")] private string? InitialTheme { get; set; }
    [CascadingParameter(Name = "ThemeChoice")] private string? InitialChoice { get; set; }
    private bool dark, navOpen, profileOpen, themeOpen;
    private string choice = ThemePreferences.Light;
    private string query = "";
    private ElementReference themeMenu, themeButton, profileMenu, profileButton;
    private Dismisser? themeDismisser, profileDismisser;
    private DotNetObjectReference<MainLayout>? self;

    private bool OnSecurityPage => Nav.ToBaseRelativePath(Nav.Uri).StartsWith("account/security", StringComparison.OrdinalIgnoreCase);

    protected override void OnInitialized()
    {
        dark = InitialTheme == "dark";
        choice = ThemePreference.Normalize(InitialChoice);
        Nav.LocationChanged += OnLocationChanged;
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (!firstRender) return;
        themeDismisser = new Dismisser(JS, escape => InvokeAsync(() => CloseThemeMenu(escape)));
        profileDismisser = new Dismisser(JS, escape => InvokeAsync(() => CloseProfile(escape)));
        // "System" follows the device, including when it switches while the page is open.
        self = DotNetObjectReference.Create(this);
        var deviceDark = await JS.InvokeAsync<bool>("ctPortal.watchScheme", self);
        if (choice == ThemePreferences.System && deviceDark != dark)
        {
            dark = deviceDark;
            StateHasChanged();
        }
    }

    [JSInvokable]
    public Task SchemeChanged(bool deviceDark) => InvokeAsync(() =>
    {
        if (choice != ThemePreferences.System || dark == deviceDark) return;
        dark = deviceDark;
        StateHasChanged();
    });

    private void OnLocationChanged(object? sender, Microsoft.AspNetCore.Components.Routing.LocationChangedEventArgs e) => _ = InvokeAsync(async () =>
    {
        navOpen = false;
        await CloseThemeMenu(false);
        await CloseProfile(false);
        StateHasChanged();
    });

    /// <summary>Public pages: a simple light/dark switch, kept in the cookie only.</summary>
    private async Task ToggleTheme()
    {
        dark = !dark;
        choice = dark ? ThemePreferences.Dark : ThemePreferences.Light;
        await JS.InvokeVoidAsync("ctPortal.setTheme", choice);
    }

    private static string ThemeName(string option) => option switch { ThemePreferences.Dark => "Dark", ThemePreferences.System => "System", _ => "Light" };
    private static string ThemeIcon(string option) => option switch { ThemePreferences.Dark => "moon", ThemePreferences.System => "monitor", _ => "sun" };

    private async Task ToggleThemeMenu()
    {
        if (themeOpen) { await CloseThemeMenu(false); return; }
        await CloseProfile(false);
        themeOpen = true;
        StateHasChanged();
        if (themeDismisser is not null) await themeDismisser.OpenAsync(themeMenu);
    }

    private async Task CloseThemeMenu(bool returnFocus)
    {
        if (!themeOpen) return;
        themeOpen = false;
        if (themeDismisser is not null) await themeDismisser.CloseAsync();
        StateHasChanged();
        if (returnFocus) await themeButton.FocusAsync();
    }

    /// <summary>Applies the theme at once, keeps it in the cookie, and saves it on the account.</summary>
    private async Task ChooseTheme(string option)
    {
        choice = option;
        dark = option == ThemePreferences.Dark || (option == ThemePreferences.System && await JS.InvokeAsync<bool>("ctPortal.prefersDark"));
        await JS.InvokeVoidAsync("ctPortal.setTheme", option);
        await CloseThemeMenu(true);
        try { await Api.SaveMyPreferencesAsync(new UpdatePreferencesRequest(option)); }
        catch (Exception ex)
        {
            Logger.LogWarning(ex, "Saving the theme preference failed");
            Toasts.Error("Theme applied in this browser, but it could not be saved to your account.");
        }
    }

    private async Task ToggleProfile()
    {
        if (profileOpen) { await CloseProfile(false); return; }
        await CloseThemeMenu(false);
        profileOpen = true;
        StateHasChanged();
        if (profileDismisser is not null) await profileDismisser.OpenAsync(profileMenu);
    }

    private async Task CloseProfile(bool returnFocus)
    {
        if (!profileOpen) return;
        profileOpen = false;
        if (profileDismisser is not null) await profileDismisser.CloseAsync();
        StateHasChanged();
        if (returnFocus) await profileButton.FocusAsync();
    }

    /// <summary>An exact tracking-number match opens the shipment; anything else opens the filtered list.</summary>
    private async Task Search()
    {
        var text = query.Trim();
        if (text.Length == 0) return;
        try
        {
            var result = await Api.GetShipmentsAsync(new ShipmentListQuery { Search = text, PageSize = 2 });
            var normalized = new string(text.Where(char.IsLetterOrDigit).ToArray());
            if (result.Items is [var only] && string.Equals(only.TrackingNumber, normalized, StringComparison.OrdinalIgnoreCase))
            {
                query = "";
                Nav.NavigateTo($"/admin/shipment/{only.Id}");
                return;
            }
        }
        catch (Exception) { /* fall back to the list, which shows its own error state */ }
        Nav.NavigateTo($"/admin/shipments?search={Uri.EscapeDataString(text)}");
    }

    /// <summary>Path and query must both match, so "Pickup queue" and "Shipments" are not highlighted together.</summary>
    private bool IsActive(string href)
    {
        var current = "/" + Nav.ToBaseRelativePath(Nav.Uri);
        var (path, query) = Split(current);
        var (targetPath, targetQuery) = Split(href);
        if (!string.Equals(path, targetPath, StringComparison.OrdinalIgnoreCase))
            return (targetPath == "/admin/shipments" && href == targetPath && path.StartsWith("/admin/shipment/", StringComparison.OrdinalIgnoreCase))
                   || (targetPath is "/admin/manifests" or "/admin/deliveries" or "/admin/invoices" or "/admin/reports" or "/admin/customers" && path.StartsWith(targetPath + "/", StringComparison.OrdinalIgnoreCase));
        if (targetQuery.Length == 0)
            return !query.Contains("status=", StringComparison.OrdinalIgnoreCase) && !query.Contains("delayed=", StringComparison.OrdinalIgnoreCase);
        return query.Contains(targetQuery, StringComparison.OrdinalIgnoreCase);
    }

    private static (string Path, string Query) Split(string url)
    {
        var i = url.IndexOf('?');
        return i < 0 ? (url.TrimEnd('/') is "" ? "/" : url.TrimEnd('/'), "") : (url[..i].TrimEnd('/'), url[(i + 1)..]);
    }

    public async ValueTask DisposeAsync()
    {
        Nav.LocationChanged -= OnLocationChanged;
        if (themeDismisser is not null) await themeDismisser.DisposeAsync();
        if (profileDismisser is not null) await profileDismisser.DisposeAsync();
        if (self is not null)
        {
            try { await JS.InvokeVoidAsync("ctPortal.unwatchScheme"); }
            catch (JSDisconnectedException) { }
            self.Dispose();
        }
    }
}
