namespace CourierTracking.Web.Services;

/// <summary>Display text for customer accounts (Phase 11).</summary>
public static class CustomerText
{
    public static string Status(string status) => status switch { "OnHold" => "On hold", _ => status };
    /// <summary>Indian numbers stored as +91XXXXXXXXXX or a bare 10 digits read better grouped: +91 98111 40001.</summary>
    public static string? Mobile(string? mobile) => mobile switch
    {
        { Length: 13 } m when m.StartsWith("+91", StringComparison.Ordinal) => $"+91 {m[3..8]} {m[8..]}",
        { Length: 10 } m when m.All(char.IsAsciiDigit) => $"{m[..5]} {m[5..]}",
        _ => mobile,
    };
    public static string StatusTone(string status) => status switch { "Active" => "success", "OnHold" => "warning", _ => "muted" };
    public static string Terms(int? days, int companyDays) => days is { } d ? (d == 0 ? "Due on issue" : $"{d} days") : $"Company standard ({companyDays} days)";

    public static string ActivityIcon(string kind) => kind switch
    {
        "Booking" => "package",
        "Invoice" => "receipt",
        "Payment" => "wallet",
        "Note" => "message",
        "StatusChanged" => "lock",
        "CreditTermsChanged" or "PricingChanged" => "calculator",
        "AddressAdded" or "AddressUpdated" or "AddressRemoved" => "map-pin",
        "Created" => "plus",
        _ => "edit",
    };

    public static string ActivityLabel(string kind) => kind switch
    {
        "Created" => "Account opened",
        "ProfileUpdated" => "Details changed",
        "AddressAdded" or "AddressUpdated" or "AddressRemoved" => "Address",
        "CreditTermsChanged" => "Credit terms",
        "PricingChanged" => "Contract rate",
        "StatusChanged" => "Status",
        _ => kind,
    };
}
