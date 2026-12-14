using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class TrendChart
{
    [Parameter, EditorRequired] public IReadOnlyList<DailyTrendDto> Days { get; set; } = [];
    [Parameter] public string AriaLabel { get; set; } = "Daily bookings and deliveries";

    private int Max => NiceMax(Days.Count == 0 ? 0 : Days.Max(d => Math.Max(d.Booked, d.Delivered)));
    private IEnumerable<int> Ticks
    {
        get
        {
            var max = Max;
            var step = Math.Max(1, max / 4);
            for (var v = 0; v <= max; v += step) yield return v;
        }
    }
    private string Pct(int value) => (Max == 0 ? 0 : value * 100.0 / Max).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    /// <summary>Labels are counted back from the last day, so today is always labelled and labels never collide.</summary>
    private bool ShowLabel(int i) => Days.Count <= 10 || (Days.Count - 1 - i) % (int)Math.Ceiling(Days.Count / 8.0) == 0;
    private static string Label(DateOnly date, bool full) =>
        date.ToString(full ? "ddd, dd MMM yyyy" : "dd MMM", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Rounds the axis maximum up to 4, 8, 20, 40… so the four gridlines land on whole numbers.</summary>
    private static int NiceMax(int value)
    {
        if (value <= 4) return 4;
        var magnitude = (int)Math.Pow(10, Math.Floor(Math.Log10(value)));
        foreach (var m in new[] { 1, 2, 4, 5, 8, 10 })
            if (m * magnitude >= value && (m * magnitude) % 4 == 0) return m * magnitude;
        return (int)Math.Ceiling(value / 4.0) * 4;
    }
}
