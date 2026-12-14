using System.Globalization;

namespace CourierTracking.Web.Components.Portal.Charts;

/// <summary>A series in a chart. <paramref name="Slot"/> picks the categorical colour (1 = blue, 2 = aqua; validated pair).</summary>
public sealed record ChartSeries(string Name, int Slot);

/// <summary>One X position: a short axis label, a full label for tooltips and the table, and one value per series (null = no data).</summary>
public sealed record ChartPoint(string Label, string FullLabel, IReadOnlyList<double?> Values);

public static class ChartScale
{
    private static readonly CultureInfo Invariant = CultureInfo.InvariantCulture;

    /// <summary>
    /// Rounds the axis maximum up so it splits into three to five equal gridline steps of 1, 2, 2.5 or 5 × 10ⁿ
    /// (for example 42 → 50 in steps of 10; 17,200 → 20,000 in steps of 5,000). Steps are whole numbers for counts.
    /// </summary>
    public static double NiceMax(double value, double minimum = 4)
    {
        if (value <= minimum) return minimum;
        var step = Step(value);
        return Math.Max(3, Math.Ceiling(value / step - 1e-9)) * step;
    }

    /// <summary>Gridline values from 0 to <paramref name="max"/> (a value from <see cref="NiceMax"/> or a fixed maximum such as 100).</summary>
    public static IReadOnlyList<double> Ticks(double max)
    {
        if (max <= 0) return [0];
        foreach (var step in Steps(max / 5))
        {
            if (step > max) break;
            var count = max / step;
            if (count <= 5 + 1e-9 && Math.Abs(count - Math.Round(count)) < 1e-9)
                return Enumerable.Range(0, (int)Math.Round(count) + 1).Select(i => i * step).ToList();
        }
        return Enumerable.Range(0, 5).Select(i => max * i / 4).ToList();
    }

    /// <summary>The smallest clean step that covers <paramref name="value"/> in at most five steps.</summary>
    private static double Step(double value) => Steps(value / 5).First(s => value / s <= 5 + 1e-9);

    private static IEnumerable<double> Steps(double atLeast)
    {
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(atLeast, 1e-9))));
        for (var m = magnitude; ; m *= 10)
            foreach (var f in new[] { 1, 2, 2.5, 5 })
            {
                var step = f * m;
                if (step < 1 || (f == 2.5 && m < 10) || step < atLeast - 1e-9) continue;
                yield return step;
            }
    }

    /// <summary>Percentage of the axis, formatted for inline CSS (always a dot decimal separator).</summary>
    public static string Pct(double value, double max) => (max <= 0 ? 0 : Math.Clamp(value / max * 100, 0, 100)).ToString("0.##", Invariant);

    public static string Num(double value) => value.ToString("0.###", Invariant);

    /// <summary>Axis labels are counted back from the last point, so the latest is always labelled and labels never collide.</summary>
    public static bool ShowLabel(int index, int count, int maxLabels = 8) =>
        count <= maxLabels + 2 || (count - 1 - index) % (int)Math.Ceiling(count / (double)maxLabels) == 0;
}
