using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingStatusBadge
{
    [Parameter, EditorRequired] public string Title { get; set; } = "";
    [Parameter] public string Tone { get; set; } = "neutral";
    [Parameter] public string Icon { get; set; } = "info";
}
