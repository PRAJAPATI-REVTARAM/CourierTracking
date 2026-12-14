using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal.Charts;

public partial class ChartTable
{
    [Parameter, EditorRequired] public IReadOnlyList<ChartPoint> Points { get; set; } = [];
    [Parameter, EditorRequired] public IReadOnlyList<ChartSeries> Series { get; set; } = [];
    [Parameter, EditorRequired] public Func<double, string> Format { get; set; } = v => v.ToString();
    [Parameter] public string FirstColumn { get; set; } = "Period";
}
