using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class ToastHost
{
    [Inject] private ToastService Toasts { get; set; } = default!;

    protected override void OnInitialized() => Toasts.Changed += OnChanged;
    private void OnChanged() => _ = InvokeAsync(StateHasChanged);
    public void Dispose() => Toasts.Changed -= OnChanged;
}
