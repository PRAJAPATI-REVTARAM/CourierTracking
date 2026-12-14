using System.Globalization;

namespace CourierTracking.Web.Services;

/// <summary>Display names and badge styles shared by the operations pages.</summary>
public static class PortalText
{
    public static string Status(string status) => status switch
    {
        "PickupScheduled" => "Pickup scheduled",
        "PickupFailed" => "Pickup failed",
        "PickedUp" => "Picked up",
        "ReceivedAtOrigin" => "At origin hub",
        "InTransit" => "In transit",
        "ArrivedAtDestination" => "At destination branch",
        "OutForDelivery" => "Out for delivery",
        "DeliveryFailed" => "Delivery failed",
        "OnHold" => "On hold",
        "AddressIssue" => "Address issue",
        "Damaged" => "Damaged",
        "Lost" => "Lost / investigating",
        "ReturnInitiated" => "Returning to sender",
        "Returned" => "Returned to sender",
        _ => status,
    };

    public static string StatusTone(string status) => status switch
    {
        "Delivered" => "success",
        "PickupScheduled" or "InTransit" or "PickedUp" or "ReceivedAtOrigin" or "ArrivedAtDestination" => "info",
        "OutForDelivery" or "OnHold" or "AddressIssue" or "PickupFailed" or "ReturnInitiated" => "warning",
        "DeliveryFailed" or "Damaged" or "Lost" => "danger",
        "Cancelled" or "Returned" => "muted",
        _ => "neutral",
    };

    public static bool IsHold(string status) => status is "OnHold" or "AddressIssue" or "Damaged" or "Lost";
    public static bool IsTerminal(string status) => status is "Delivered" or "Cancelled" or "Returned";

    // Reason codes (values the API accepts) with staff-facing labels, in the order shown in drop-downs.
    public static readonly IReadOnlyList<(string Code, string Label)> PickupFailureReasons =
    [
        ("SenderUnavailable", "Sender not available"), ("PremisesClosed", "Premises closed"), ("PackageNotReady", "Package not ready"),
        ("AddressIncorrect", "Address incorrect or not found"), ("SenderRefused", "Sender refused / cancelled"), ("OutOfTime", "Ran out of time on the route"), ("Other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Code, string Label)> DeliveryFailureReasons =
    [
        ("RecipientUnavailable", "Recipient not available"), ("PremisesClosed", "Premises closed"), ("AddressIncorrect", "Address incorrect or not found"),
        ("RecipientRefused", "Recipient refused"), ("CodNotReady", "Cash not ready (COD)"), ("RescheduleRequested", "Recipient asked for another day"),
        ("AreaInaccessible", "Area not accessible"), ("Other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Code, string Label)> ReturnReasons =
    [
        ("RecipientRefused", "Recipient refused"), ("MaxAttemptsReached", "Delivery attempts exhausted"), ("AddressUnresolved", "Address could not be resolved"),
        ("SenderRequested", "Sender asked for it back"), ("Damaged", "Damaged"), ("Undeliverable", "Undeliverable"), ("Other", "Other"),
    ];

    public static readonly IReadOnlyList<(string Code, string Label)> HoldTypes =
    [
        ("OnHold", "On hold"), ("AddressIssue", "Address issue"), ("Damaged", "Damaged"), ("Lost", "Lost / missing"),
    ];

    public static readonly IReadOnlyList<(string Code, string Label)> Relationships =
    [
        ("Self", "Recipient (self)"), ("Family", "Family member"), ("Colleague", "Colleague"), ("Neighbour", "Neighbour"),
        ("Security", "Security guard"), ("Reception", "Reception / front desk"), ("Other", "Other"),
    ];

    public static string Label(IReadOnlyList<(string Code, string Label)> list, string? code) =>
        list.FirstOrDefault(x => x.Code == code).Label ?? code ?? "—";

    public static string ManifestTone(string status) => status switch
    {
        "Open" => "info", "Dispatched" => "warning", "Closed" => "success", _ => "muted",
    };

    public static string Service(string service) => service switch { "SameDay" => "Same day", _ => service };
    public static string Payment(string mode) => mode switch { "CashOnDelivery" => "Cash on delivery", "ToPay" => "To pay", _ => mode };
    public static string Role(string role) => role switch
    {
        "BranchManager" => "Branch manager",
        "DeliveryAgent" => "Delivery agent",
        "Admin" => "Administrator",
        _ => role,
    };
    public static string BranchType(string type) => type switch { "HeadOffice" => "Head office", _ => type };

    private static readonly CultureInfo India = CultureInfo.GetCultureInfo("en-IN");

    /// <summary>Rupee amount with Indian digit grouping, e.g. ₹1,25,000.00.</summary>
    public static string Money(decimal amount) => "₹" + amount.ToString("#,##0.00", India);
    public static string Number(int value) => value.ToString("#,##0", India);
    /// <summary>Axis-style rupees in the Indian system: ₹950, ₹12.5K, ₹4.2L (lakh), ₹1.3Cr (crore).</summary>
    public static string CompactMoney(decimal amount)
    {
        var a = Math.Abs(amount);
        var sign = amount < 0 ? "-" : "";
        string Fmt(decimal v, string unit) => sign + "₹" + v.ToString("0.#", CultureInfo.InvariantCulture) + unit;
        return a < 1_000m ? Fmt(a, "") : a < 1_00_000m ? Fmt(a / 1_000m, "K") : a < 1_00_00_000m ? Fmt(a / 1_00_000m, "L") : Fmt(a / 1_00_00_000m, "Cr");
    }
    public static string Weight(decimal kg) => kg.ToString("0.###", CultureInfo.InvariantCulture) + " kg";
    /// <summary>For stored weights: shipments booked before weights were captured hold 0, which must not read as a real weight.</summary>
    public static string RecordedWeight(decimal kg) => kg > 0 ? Weight(kg) : "Not recorded";
    public static string Date(DateOnly? date) => date?.ToString("dd MMM yyyy", CultureInfo.InvariantCulture) ?? "—";
    public static string Rate(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture) + "%";
    public static string Decimal(decimal value) => value.ToString("0.##", CultureInfo.InvariantCulture);

    // Phase 7 — billing and notifications
    public static string InvoiceStatus(string status) => status switch { "PartiallyPaid" => "Partly paid", _ => status };
    public static string InvoiceTone(string status, bool overdue) => status switch
    {
        "Paid" => "success", "Void" => "muted", _ when overdue => "danger", "PartiallyPaid" => "warning", _ => "info",
    };
    public static string CodStatus(string status) => status switch { "Collected" => "With agent", "Deposited" => "At branch", _ => status };
    public static string CodTone(string status) => status switch { "Collected" => "warning", "Deposited" => "info", _ => "success" };
    public static string PaymentMethod(string? method) => method switch { "Upi" => "UPI", "BankTransfer" => "Bank transfer", null => "—", _ => method };
    public static string Zone(string zone) => zone switch { "WithinState" => "Within state", _ => zone };
    public static string NotificationTone(string status) => status switch
    {
        "Sent" => "success", "Pending" => "info", "Failed" => "danger", "Skipped" => "warning", _ => "muted",
    };
    private static readonly string[] Ones =
        ["", "One", "Two", "Three", "Four", "Five", "Six", "Seven", "Eight", "Nine", "Ten", "Eleven", "Twelve", "Thirteen", "Fourteen",
         "Fifteen", "Sixteen", "Seventeen", "Eighteen", "Nineteen"];
    private static readonly string[] Tens = ["", "", "Twenty", "Thirty", "Forty", "Fifty", "Sixty", "Seventy", "Eighty", "Ninety"];

    /// <summary>Rupee amount in words with the Indian system (lakh, crore), as printed on invoices, e.g. "Rupees One Lakh Twenty Thousand and Fifty Paise Only".</summary>
    public static string AmountInWords(decimal amount)
    {
        amount = Math.Round(Math.Abs(amount), 2, MidpointRounding.AwayFromZero);
        var rupees = (long)Math.Truncate(amount);
        var paise = (int)((amount - rupees) * 100);
        var words = rupees == 0 ? "Zero" : IndianWords(rupees);
        return $"Rupees {words}{(paise > 0 ? $" and {Below100(paise)} Paise" : "")} Only";
    }

    private static string IndianWords(long n)
    {
        var parts = new List<string>();
        void Take(long divisor, string name)
        {
            if (n < divisor) return;
            parts.Add((divisor == 10_000_000 ? IndianWords(n / divisor) : Below100((int)(n / divisor))) + " " + name);
            n %= divisor;
        }
        Take(10_000_000, "Crore");
        Take(100_000, "Lakh");
        Take(1_000, "Thousand");
        Take(100, "Hundred");
        if (n > 0) parts.Add(Below100((int)n));
        return string.Join(" ", parts);
    }

    private static string Below100(int n) => n < 20 ? Ones[n] : Tens[n / 10] + (n % 10 > 0 ? " " + Ones[n % 10] : "");

    public static string Channel(string channel) => channel switch { "Sms" => "SMS", _ => channel };

    public static string Percent(double? value) => value is null ? "—" : value.Value.ToString("0.#", CultureInfo.InvariantCulture) + "%";

    // Phase 9 audit log labels.
    public static string AuditAction(string action) => action switch
    {
        "SignIn" => "Signed in",
        "SignInFailed" => "Sign-in failed",
        "LockedOut" => "Locked out",
        "SignOut" => "Signed out",
        "MfaChallengeFailed" => "Wrong code",
        "RecoveryCodeUsed" => "Recovery code used",
        "MfaEnabled" => "2-step on",
        "MfaDisabled" => "2-step off",
        "MfaReset" => "2-step reset",
        "RecoveryCodesGenerated" => "New recovery codes",
        "TokenIssued" => "API sign-in",
        "TokenRefreshed" => "API token refreshed",
        "TokenRefreshRejected" => "API token reused",
        "TokenRevoked" => "API sign-out",
        "AccessDenied" => "Access denied",
        "Exported" => "Exported",
        _ => action,
    };

    public static string AuditEntity(string type) => type switch
    {
        "StaffAccount" => "Staff account",
        "RoleAssignment" => "Role",
        "ShipmentCharge" => "Charges",
        "RateCard" => "Rate card",
        "BillingSettings" => "Pricing & tax",
        "InvoicePayment" => "Payment",
        "CodCollection" => "COD",
        "NotificationTemplate" => "Template",
        "AuditLog" => "Audit log",
        _ => type,
    };

    /// <summary>"Receiver.AddressLine1" → "Receiver address line 1".</summary>
    public static string AuditProperty(string property)
    {
        var text = new System.Text.StringBuilder();
        foreach (var ch in property.Replace(".", " ", StringComparison.Ordinal))
        {
            if ((char.IsUpper(ch) || char.IsDigit(ch)) && text.Length > 0 && text[^1] != ' ') text.Append(' ');
            text.Append(text.Length == 0 ? ch : char.ToLowerInvariant(ch));
        }
        // Drop "id" and "utc" only as whole words: "BranchId" → "Branch", but "IdentityNumber" keeps its "id".
        return string.Join(' ', text.ToString().Split(' ').Where((word, i) => i == 0 || word is not ("id" or "utc")));
    }
}
