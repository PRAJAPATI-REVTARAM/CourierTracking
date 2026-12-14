using System.Globalization;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Shared;

/// <summary>A from/to date range. Either end may be empty (open-ended); presets fill both.</summary>
public readonly record struct DateRange(DateOnly? From, DateOnly? To);

public partial class DateRangePicker : IAsyncDisposable
{
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public string Label { get; set; } = "Date";
    [Parameter] public DateOnly? From { get; set; }
    [Parameter] public DateOnly? To { get; set; }
    /// <summary>Today in the business time zone, so "Today" and "Last 7 days" match the server's day boundaries.</summary>
    [Parameter, EditorRequired] public DateOnly Today { get; set; }
    [Parameter] public EventCallback<DateRange> OnChange { get; set; }
    [Parameter] public bool AllowFuture { get; set; }
    /// <summary>No visible label above the button (the label is still announced).</summary>
    [Parameter] public bool Inline { get; set; }

    private readonly string labelId = "range-" + Guid.NewGuid().ToString("N")[..8];
    private string valueId => labelId + "-value";
    private ElementReference container, trigger;
    private Dismisser? dismisser;
    private bool open;
    private DateOnly? draftFrom, draftTo;
    private string? error;

    private sealed record Preset(string Name, DateOnly? From, DateOnly? To);

    private IReadOnlyList<Preset> Presets
    {
        get
        {
            var monthStart = new DateOnly(Today.Year, Today.Month, 1);
            return
            [
                new("Any date", null, null),
                new("Today", Today, Today),
                new("Yesterday", Today.AddDays(-1), Today.AddDays(-1)),
                new("Last 7 days", Today.AddDays(-6), Today),
                new("Last 30 days", Today.AddDays(-29), Today),
                new("This month", monthStart, Today),
                new("Last month", monthStart.AddMonths(-1), monthStart.AddDays(-1)),
            ];
        }
    }

    private bool IsCurrent(Preset p) => p.From == From && p.To == To;

    private string Summary
    {
        get
        {
            var preset = Presets.FirstOrDefault(IsCurrent);
            if (preset is not null) return preset.Name;
            static string D(DateOnly d) => d.ToString("dd MMM yyyy", CultureInfo.InvariantCulture);
            return (From, To) switch
            {
                ({ } f, { } t) when f == t => D(f),
                ({ } f, { } t) => $"{D(f)} – {D(t)}",
                ({ } f, null) => $"From {D(f)}",
                (null, { } t) => $"Up to {D(t)}",
                _ => "Any date",
            };
        }
    }

    protected override void OnAfterRender(bool firstRender)
    {
        if (firstRender) dismisser = new Dismisser(JS, escape => InvokeAsync(() => CloseAsync(escape)));
    }

    private async Task Toggle()
    {
        if (open) { await CloseAsync(false); return; }
        draftFrom = From;
        draftTo = To;
        error = null;
        open = true;
        StateHasChanged();
        if (dismisser is not null) await dismisser.OpenAsync(container);
    }

    private async Task CloseAsync(bool returnFocus)
    {
        if (!open) return;
        open = false;
        if (dismisser is not null) await dismisser.CloseAsync();
        StateHasChanged();
        if (returnFocus) await trigger.FocusAsync();
    }

    private async Task ApplyPreset(Preset p)
    {
        await CloseAsync(true);
        await OnChange.InvokeAsync(new DateRange(p.From, p.To));
    }

    private async Task ApplyCustom()
    {
        if (draftFrom is { } f && draftTo is { } t && f > t) { error = "The start date must be on or before the end date."; return; }
        if (!AllowFuture && (draftFrom > Today || draftTo > Today)) { error = "Dates cannot be in the future."; return; }
        await CloseAsync(true);
        await OnChange.InvokeAsync(new DateRange(draftFrom, draftTo));
    }

    private async Task ClearAsync()
    {
        await CloseAsync(true);
        await OnChange.InvokeAsync(new DateRange(null, null));
    }

    public async ValueTask DisposeAsync()
    {
        if (dismisser is not null) await dismisser.DisposeAsync();
    }
}
