using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingSearchBox
{
    private readonly string inputId = "tn-" + Guid.NewGuid().ToString("N")[..8];
    private string errorId => inputId + "-error";
    private string hintId => inputId + "-hint";
    private string text = "";
    private string? error;
    private string? lastValue;

    /// <summary>Pre-fills the box (e.g. with the number currently displayed).</summary>
    [Parameter] public string? Value { get; set; }
    [Parameter] public bool Busy { get; set; }
    [Parameter] public bool Compact { get; set; }
    [Parameter] public string Placeholder { get; set; } = "Enter or paste your tracking ID";

    /// <summary>Receives the normalised tracking number.</summary>
    [Parameter] public EventCallback<string> OnSearch { get; set; }

    protected override void OnParametersSet()
    {
        if (Value != lastValue)
        {
            lastValue = Value;
            text = Value ?? "";
            error = null;
        }
    }

    private async Task SubmitAsync()
    {
        if (Busy) return;
        if (!CourierTracking.Domain.TrackingNumber.TryNormalize(text, out var normalized))
        {
            error = string.IsNullOrWhiteSpace(text)
                ? "Enter your tracking number."
                : "That doesn't look like a tracking number. It should contain 8 to 32 letters and digits, e.g. CRX2026000001.";
            return;
        }

        error = null;
        text = normalized;
        await OnSearch.InvokeAsync(normalized);
    }
}
