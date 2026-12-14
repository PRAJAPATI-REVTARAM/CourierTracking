using System.ComponentModel.DataAnnotations;
using Microsoft.Extensions.Options;

namespace CourierTracking.Application.Features.Operations;

/// <summary>Business time zone used for "today", dashboard periods, delays and SLA dates (section "Operations").</summary>
public sealed class OperationsOptions
{
    public const string SectionName = "Operations";

    /// <summary>IANA or Windows time zone id, for example <c>Asia/Kolkata</c>.</summary>
    [Required] public string TimeZone { get; set; } = "Asia/Kolkata";

    /// <summary>Short label shown next to times, for example <c>IST</c>.</summary>
    [Required, StringLength(10)] public string TimeZoneLabel { get; set; } = "IST";
}

/// <summary>Converts between UTC instants and business-local calendar dates.</summary>
public sealed class OperationsClock
{
    private readonly TimeProvider time;

    public OperationsClock(TimeProvider time, IOptions<OperationsOptions> options)
    {
        this.time = time;
        Zone = TimeZoneInfo.FindSystemTimeZoneById(options.Value.TimeZone);
        ZoneLabel = options.Value.TimeZoneLabel;
    }

    public TimeZoneInfo Zone { get; }
    public string ZoneLabel { get; }
    public DateTime UtcNow => time.GetUtcNow().UtcDateTime;
    public DateOnly Today => LocalDate(UtcNow);

    public DateOnly LocalDate(DateTime utc) =>
        DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(DateTime.SpecifyKind(utc, DateTimeKind.Utc), Zone));

    /// <summary>The UTC instant at which <paramref name="date"/> begins in the business time zone.</summary>
    public DateTime StartOfDayUtc(DateOnly date)
    {
        var local = date.ToDateTime(TimeOnly.MinValue, DateTimeKind.Unspecified);
        // In zones whose DST change happens at midnight, local midnight may not exist: the day starts at the first valid minute.
        while (Zone.IsInvalidTime(local)) local = local.AddMinutes(15);
        return TimeZoneInfo.ConvertTimeToUtc(local, Zone);
    }
}
