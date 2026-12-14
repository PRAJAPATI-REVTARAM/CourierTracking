using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class PageHeader
{
    [Parameter, EditorRequired] public string Title { get; set; } = "";
    [Parameter] public string? Subtitle { get; set; }
    [Parameter] public RenderFragment? SubContent { get; set; }
    [Parameter] public RenderFragment? Actions { get; set; }
    /// <summary>Breadcrumb trail; the last entry (href null) is the current page.</summary>
    [Parameter] public IReadOnlyList<(string Label, string? Href)> Crumbs { get; set; } = [];
}
