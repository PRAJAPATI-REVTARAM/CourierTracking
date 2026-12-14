using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class BarList
{
    [Parameter, EditorRequired] public IReadOnlyList<(string Label, int Value, string? Href)> Items { get; set; } = [];
    [Parameter] public string AriaLabel { get; set; } = "";
    private string Width(int value)
    {
        var max = Items.Count == 0 ? 0 : Items.Max(x => x.Value);
        return (max == 0 ? 0 : Math.Max(value * 100.0 / max, value > 0 ? 1.5 : 0)).ToString("0.##", System.Globalization.CultureInfo.InvariantCulture);
    }
}
