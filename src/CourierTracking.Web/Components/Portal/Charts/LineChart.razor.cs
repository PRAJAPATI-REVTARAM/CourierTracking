using System.Text;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal.Charts;

public partial class LineChart
{
    [Parameter, EditorRequired] public IReadOnlyList<ChartPoint> Points { get; set; } = [];
    [Parameter, EditorRequired] public IReadOnlyList<ChartSeries> Series { get; set; } = [];
    [Parameter] public string AriaLabel { get; set; } = "";
    [Parameter] public string FirstColumn { get; set; } = "Period";
    [Parameter] public Func<double, string> ValueFormat { get; set; } = v => v.ToString("#,##0");
    [Parameter] public Func<double, string>? TickFormat { get; set; }
    /// <summary>Fixed axis maximum (for example 100 for percentages); otherwise a clean value above the data.</summary>
    [Parameter] public double? FixedMax { get; set; }

    private double Max => FixedMax ?? ChartScale.NiceMax(Points.SelectMany(p => p.Values).Max(v => v ?? 0));
    private IReadOnlyList<double> Ticks => ChartScale.Ticks(Max);
    private string AxisFormat(double v) => (TickFormat ?? ValueFormat)(v);
    private string Value(double? v) => v is { } x ? ValueFormat(x) : "—";
    private string Describe(ChartPoint p) => $"{p.FullLabel}: " + string.Join(", ", Series.Select((s, i) => $"{s.Name} {Value(p.Values[i])}"));

    /// <summary>Centre of slot <paramref name="i"/> as a percentage of the plot width.</summary>
    private string X(int i) => ChartScale.Num((i + 0.5) * 100 / Math.Max(1, Points.Count));
    private string Y(double v) => ChartScale.Num(100 - double.Parse(ChartScale.Pct(v, Max), System.Globalization.CultureInfo.InvariantCulture));

    /// <summary>One path per run of consecutive values; a month without data breaks the line instead of inventing a value.</summary>
    private IEnumerable<string> Paths(int series)
    {
        var path = new StringBuilder();
        var run = 0;
        for (var i = 0; i < Points.Count; i++)
        {
            if (Points[i].Values[series] is { } v)
            {
                path.Append(run == 0 ? "M" : " L").Append(X(i)).Append(' ').Append(Y(v));
                run++;
            }
            else
            {
                if (run > 1) yield return path.ToString();
                path.Clear(); run = 0;
            }
        }
        if (run > 1) yield return path.ToString();
    }

    private int? LastIndex(int series)
    {
        for (var i = Points.Count - 1; i >= 0; i--) if (Points[i].Values[series] is not null) return i;
        return null;
    }

    private bool IsEnd(int series, int index) => LastIndex(series) == index;

    /// <summary>End labels are shown only when every series ends at the last point and the ends are at least 12% of the height apart.</summary>
    private bool EndLabelsFit
    {
        get
        {
            var ends = Enumerable.Range(0, Series.Count).Select(s => LastIndex(s) is { } i ? Points[i].Values[s]!.Value / Max * 100 : (double?)null).ToList();
            if (ends.Any(e => e is null) || Enumerable.Range(0, Series.Count).Any(s => LastIndex(s) != Points.Count - 1)) return false;
            var sorted = ends.Select(e => e!.Value).Order().ToList();
            return sorted.Zip(sorted.Skip(1)).All(p => p.Second - p.First >= 12);
        }
    }
}
