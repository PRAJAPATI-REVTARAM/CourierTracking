namespace CourierTracking.Application.Features.Tracking;

/// <summary>Human-readable wait times for rate-limit messages ("30 seconds", "10 minutes").</summary>
public static class RetryAfterText
{
    public static string Describe(int seconds)
    {
        if (seconds <= 90) return seconds <= 1 ? "a second" : $"{seconds} seconds";
        var minutes = (int)Math.Ceiling(seconds / 60d);
        return minutes == 1 ? "a minute" : $"{minutes} minutes";
    }
}
