using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Web;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Portal;

public partial class ConfirmDialog
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    private readonly string id = "dlg" + Guid.NewGuid().ToString("N")[..8];
    private bool wasOpen;
    [Parameter] public bool Open { get; set; }
    [Parameter] public EventCallback<bool> OpenChanged { get; set; }
    [Parameter, EditorRequired] public string Title { get; set; } = "";
    [Parameter] public string ConfirmText { get; set; } = "Confirm";
    [Parameter] public string CancelText { get; set; } = "Cancel";
    [Parameter] public bool Danger { get; set; }
    [Parameter] public bool Wide { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter] public bool CanConfirm { get; set; } = true;
    [Parameter] public EventCallback OnConfirm { get; set; }
    [Parameter] public RenderFragment? ChildContent { get; set; }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (Open && !wasOpen)
        {
            var first = $"#{id}-title ~ * input, #{id}-title ~ * textarea, #{id}-title ~ * select";
            await JS.InvokeVoidAsync("ctPortal.focus", first);
        }
        wasOpen = Open;
    }

    private Task Confirm() => OnConfirm.InvokeAsync();
    private Task Cancel() => Busy ? Task.CompletedTask : OpenChanged.InvokeAsync(false);
    private Task KeyDown(KeyboardEventArgs e) => e.Key == "Escape" ? Cancel() : Task.CompletedTask;
}
