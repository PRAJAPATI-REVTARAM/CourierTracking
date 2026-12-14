using CourierTracking.Application.Features.Operations;

namespace CourierTracking.Application.Features.Dashboard;

/// <summary>A resolved reporting period: inclusive local dates and the matching half-open UTC range [StartUtc, EndUtc).</summary>
public sealed record DashboardRange(string Preset, string Label, DateOnly From, DateOnly To, DateTime StartUtc, DateTime EndUtc)
{
    public IEnumerable<DateOnly> Days()
    {
        for (var d = From; d <= To; d = d.AddDays(1)) yield return d;
    }
}

public static class DashboardPeriods
{
    public const string Today = "today";
    public const string Yesterday = "yesterday";
    public const string Last7Days = "last7";
    public const string Last30Days = "last30";
    public const string Custom = "custom";
    public const int MaxCustomDays = 366;

    public static readonly string[] All = [Today, Yesterday, Last7Days, Last30Days, Custom];

    /// <summary>Resolves a preset (default: last 7 days) in the business time zone. Returns an error message for invalid custom ranges.</summary>
    public static bool TryResolve(string? preset, DateOnly? from, DateOnly? to, OperationsClock clock, out DashboardRange range, out string? error)
    {
        var today = clock.Today;
        preset = string.IsNullOrWhiteSpace(preset) ? Last7Days : preset.Trim().ToLowerInvariant();
        error = null;
        range = null!;

        (DateOnly start, DateOnly end, string label) = preset switch
        {
            Today => (today, today, "Today"),
            Yesterday => (today.AddDays(-1), today.AddDays(-1), "Yesterday"),
            Last7Days => (today.AddDays(-6), today, "Last 7 days"),
            Last30Days => (today.AddDays(-29), today, "Last 30 days"),
            Custom => (from ?? default, to ?? default, ""),
            _ => (default, default, ""),
        };

        if (!All.Contains(preset)) { error = $"Unknown period '{preset}'. Use one of: {string.Join(", ", All)}."; return false; }
        if (preset == Custom)
        {
            if (from is null || to is null) { error = "Select both a start and an end date."; return false; }
            if (from > to) { error = "The start date must be on or before the end date."; return false; }
            if (to > today) { error = "The end date cannot be in the future."; return false; }
            if (to.Value.DayNumber - from.Value.DayNumber + 1 > MaxCustomDays) { error = $"Choose a range of at most {MaxCustomDays} days."; return false; }
            label = $"{from:dd MMM yyyy} – {to:dd MMM yyyy}";
        }

        range = new DashboardRange(preset, label, start, end, clock.StartOfDayUtc(start), clock.StartOfDayUtc(end.AddDays(1)));
        return true;
    }
}
