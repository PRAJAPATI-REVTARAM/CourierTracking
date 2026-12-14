using System.Globalization;
using System.Text.RegularExpressions;
using Microsoft.Extensions.Options;

namespace CourierTracking.Application.Features.Shipments;

/// <summary>
/// Tracking number format: <c>{Prefix}{year}{sequence}</c>, for example CRX2026000001. The sequence restarts each year
/// and is allocated under a database lock, so numbers are unique; a unique index on Shipments.TrackingNumber backs that up.
/// </summary>
public sealed partial class TrackingNumberOptions
{
    public const string SectionName = "TrackingNumber";

    /// <summary>2–6 capital letters (default CRX). Changing it affects new bookings only; existing numbers keep working.</summary>
    public string Prefix { get; set; } = "CRX";

    /// <summary>Minimum sequence digits, zero-padded (default 6, so 999,999 bookings a year before the number grows by a digit).</summary>
    public int SequenceDigits { get; set; } = 6;

    public string Format(int year, long sequence) =>
        Prefix + year.ToString("D4", CultureInfo.InvariantCulture) + sequence.ToString("D" + SequenceDigits, CultureInfo.InvariantCulture);

    [GeneratedRegex("^[A-Z]{2,6}$")]
    internal static partial Regex PrefixPattern();
}

public sealed class TrackingNumberOptionsValidator : IValidateOptions<TrackingNumberOptions>
{
    public ValidateOptionsResult Validate(string? name, TrackingNumberOptions options)
    {
        var errors = new List<string>();
        if (options.Prefix is null || !TrackingNumberOptions.PrefixPattern().IsMatch(options.Prefix))
            errors.Add("TrackingNumber:Prefix must be 2 to 6 capital letters (A–Z).");
        if (options.SequenceDigits is < 5 or > 9)
            errors.Add("TrackingNumber:SequenceDigits must be between 5 and 9.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }
}
