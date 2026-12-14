using System.Globalization;
using Microsoft.Extensions.Options;

namespace CourierTracking.Web.Services;

/// <summary>Formats UTC tracking timestamps in the configured customer-facing time zone.</summary>
public sealed class TrackingTimeFormatter
{
    private readonly TimeZoneInfo zone;
    private readonly string label;

    public TrackingTimeFormatter(IOptions<PublicSiteOptions> options, ILogger<TrackingTimeFormatter> logger)
    {
        var o = options.Value;
        try
        {
            zone = TimeZoneInfo.FindSystemTimeZoneById(o.DisplayTimeZone);
            label = o.DisplayTimeZoneLabel;
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            logger.LogWarning("Time zone {TimeZone} not found; tracking times will be shown in UTC.", o.DisplayTimeZone);
            zone = TimeZoneInfo.Utc;
            label = "UTC";
        }
    }

    public string ZoneLabel => label;

    public DateTime ToLocal(DateTime utc) =>
        TimeZoneInfo.ConvertTimeFromUtc(utc.Kind == DateTimeKind.Utc ? utc : DateTime.SpecifyKind(utc, DateTimeKind.Utc), zone);

    /// <summary>Converts a wall-clock time in the display zone (e.g. from a datetime-local input) to UTC.</summary>
    public DateTime ToUtc(DateTime local) =>
        TimeZoneInfo.ConvertTimeToUtc(DateTime.SpecifyKind(local, DateTimeKind.Unspecified), zone);

    /// <summary>Today's calendar date in the display time zone.</summary>
    public DateOnly Today => DateOnly.FromDateTime(ToLocal(DateTime.UtcNow));

    public string Date(DateTime utc) => ToLocal(utc).ToString("dd MMM yyyy", CultureInfo.InvariantCulture);

    public string Time(DateTime utc) => ToLocal(utc).ToString("hh:mm tt", CultureInfo.InvariantCulture) + " " + label;

    public string DateTimeText(DateTime utc) => ToLocal(utc).ToString("dd MMM yyyy, hh:mm tt", CultureInfo.InvariantCulture) + " " + label;

    /// <summary>Relative description such as "5 minutes ago", for recent events.</summary>
    public static string Relative(DateTime utc, DateTime nowUtc)
    {
        var span = nowUtc - utc;
        if (span < TimeSpan.FromMinutes(1)) return "just now";
        if (span < TimeSpan.FromHours(1)) return Plural((int)span.TotalMinutes, "minute") + " ago";
        if (span < TimeSpan.FromDays(1)) return Plural((int)span.TotalHours, "hour") + " ago";
        if (span < TimeSpan.FromDays(30)) return Plural((int)span.TotalDays, "day") + " ago";
        return "over a month ago";
    }

    private static string Plural(int value, string unit) => value == 1 ? $"1 {unit}" : $"{value} {unit}s";
}
