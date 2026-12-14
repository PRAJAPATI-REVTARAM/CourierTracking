using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class Notice
{
    [Parameter] public string? Message { get; set; }
    [Parameter] public string Kind { get; set; } = "error";
    [Parameter] public RenderFragment? ChildContent { get; set; }
}
