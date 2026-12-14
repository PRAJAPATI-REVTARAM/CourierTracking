using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal.Charts;

public partial class ColumnChart
{
    [Parameter, EditorRequired] public IReadOnlyList<ChartPoint> Points { get; set; } = [];
    [Parameter, EditorRequired] public IReadOnlyList<ChartSeries> Series { get; set; } = [];
    [Parameter] public string AriaLabel { get; set; } = "";
    [Parameter] public string FirstColumn { get; set; } = "Period";
    [Parameter] public Func<double, string> ValueFormat { get; set; } = v => v.ToString("#,##0");
    [Parameter] public Func<double, string>? TickFormat { get; set; }

    private double Max => ChartScale.NiceMax(Points.SelectMany(p => p.Values).Max(v => v ?? 0));
    private IReadOnlyList<double> Ticks => ChartScale.Ticks(Max);
    private string AxisFormat(double v) => (TickFormat ?? ValueFormat)(v);
    private string Value(double? v) => v is { } x ? ValueFormat(x) : "—";
    private string Describe(ChartPoint p) => $"{p.FullLabel}: " + string.Join(", ", Series.Select((s, i) => $"{s.Name} {Value(p.Values[i])}"));
}
