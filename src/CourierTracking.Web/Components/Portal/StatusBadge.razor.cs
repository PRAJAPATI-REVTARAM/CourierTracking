using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class StatusBadge
{
    [Parameter, EditorRequired] public string Status { get; set; } = "";
    [Parameter] public bool Delayed { get; set; }
}
