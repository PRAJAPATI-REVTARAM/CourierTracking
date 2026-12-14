using System.Globalization;
using CourierTracking.Contracts.Api;

namespace CourierTracking.Web.Services;

/// <summary>
/// Shows report cells, which arrive in invariant form (see <see cref="ReportColumnTypes"/>), the way the rest of the portal shows
/// numbers: Indian digit grouping, rupee amounts and "dd MMM yyyy" dates. Missing values show as a dash.
/// </summary>
public static class ReportFormat
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
    private static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");

    public static string Cell(string? value, string type)
    {
        if (string.IsNullOrEmpty(value)) return "—";
        return type switch
        {
            ReportColumnTypes.Money when decimal.TryParse(value, NumberStyles.Number, Inv, out var m) => PortalText.Money(m),
            ReportColumnTypes.Integer when long.TryParse(value, NumberStyles.Integer, Inv, out var n) => n.ToString("#,##0", India),
            ReportColumnTypes.Decimal when decimal.TryParse(value, NumberStyles.Number, Inv, out var d) => d.ToString("#,##0.###", India),
            ReportColumnTypes.Percent when decimal.TryParse(value, NumberStyles.Number, Inv, out var p) => p.ToString("0.0", Inv) + "%",
            ReportColumnTypes.Date when DateOnly.TryParseExact(value, "yyyy-MM-dd", Inv, DateTimeStyles.None, out var day) => day.ToString("dd MMM yyyy", Inv),
            ReportColumnTypes.DateTime when DateTime.TryParseExact(value, "yyyy-MM-dd HH:mm", Inv, DateTimeStyles.None, out var at) => at.ToString("dd MMM yyyy, HH:mm", Inv),
            _ => value,
        };
    }

    public static bool IsNumeric(string type) => ReportColumnTypes.IsNumeric(type);

    public static string GroupIcon(string group) => group switch
    {
        "Operations" => "truck",
        "Performance" => "trending",
        "Finance" => "wallet",
        "Customers" => "users",
        "Compliance" => "shield",
        _ => "list",
    };
}
