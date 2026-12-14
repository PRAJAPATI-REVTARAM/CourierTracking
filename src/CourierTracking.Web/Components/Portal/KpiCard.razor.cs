using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class KpiCard
{
    [Parameter, EditorRequired] public string Label { get; set; } = "";
    [Parameter, EditorRequired] public string Value { get; set; } = "";
    [Parameter] public string? Hint { get; set; }
    [Parameter] public string IconName { get; set; } = "package";
    /// <summary>neutral, info, success, warning or danger. Status tones always come with a label, never colour alone.</summary>
    [Parameter] public string Tone { get; set; } = "neutral";
    [Parameter] public string? Href { get; set; }
}
