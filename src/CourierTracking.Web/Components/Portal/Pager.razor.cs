using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class Pager
{
    [Parameter] public int Page { get; set; } = 1;
    [Parameter] public int PageSize { get; set; } = 20;
    [Parameter] public int Total { get; set; }
    [Parameter] public EventCallback<int> PageChanged { get; set; }
    private int Pages => Math.Max(1, (int)Math.Ceiling(Total / (double)PageSize));
    private int First => (Page - 1) * PageSize + 1;
    private int Last => Math.Min(Page * PageSize, Total);
    private Task Go(int page) => PageChanged.InvokeAsync(Math.Clamp(page, 1, Pages));
}
