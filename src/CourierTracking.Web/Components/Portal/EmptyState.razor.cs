using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class EmptyState
{
    [Parameter, EditorRequired] public string Title { get; set; } = "";
    [Parameter] public string? Text { get; set; }
    [Parameter] public string IconName { get; set; } = "search";
    [Parameter] public RenderFragment? ChildContent { get; set; }
}
