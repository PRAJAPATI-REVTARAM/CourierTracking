using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Services;

/// <summary>
/// Closes a menu or popover when the user presses outside it or presses Escape (ctPortal.dismiss in portal.js).
/// <paramref name="onDismiss"/> receives true for Escape, so the caller can return focus to the button that opened it.
/// </summary>
public sealed class Dismisser(IJSRuntime js, Func<bool, Task> onDismiss) : IAsyncDisposable
{
    private DotNetObjectReference<Dismisser>? self;
    private int? id;

    public bool IsOpen => id is not null;

    public async Task OpenAsync(ElementReference container)
    {
        if (id is not null) return;
        self ??= DotNetObjectReference.Create(this);
        id = await js.InvokeAsync<int>("ctPortal.dismiss.open", container, self);
    }

    public async Task CloseAsync()
    {
        if (id is not int current) return;
        id = null;
        try { await js.InvokeVoidAsync("ctPortal.dismiss.close", current); }
        catch (JSDisconnectedException) { }
    }

    [JSInvokable]
    public Task Dismiss(bool escape) => onDismiss(escape);

    public async ValueTask DisposeAsync()
    {
        await CloseAsync();
        self?.Dispose();
    }
}
