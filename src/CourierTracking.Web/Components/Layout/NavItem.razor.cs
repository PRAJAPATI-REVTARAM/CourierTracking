using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Layout;

public partial class NavItem
{
    [Parameter, EditorRequired] public string Href { get; set; } = "";
    [Parameter, EditorRequired] public string IconName { get; set; } = "";
    [Parameter, EditorRequired] public string Label { get; set; } = "";
    [Parameter] public bool Active { get; set; }
}
