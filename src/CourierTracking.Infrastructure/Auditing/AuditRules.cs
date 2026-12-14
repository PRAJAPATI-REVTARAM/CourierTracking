using CourierTracking.Domain;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace CourierTracking.Infrastructure.Auditing;

/// <summary>
/// Which records are audited and how. Only records whose changes matter for accountability are listed: staff accounts and
/// their roles, branches, location masters, pricing and tax settings, invoices and payments, COD collections, notification
/// templates, manual charge adjustments, and shipment bookings, edits and cancellations.
/// <para>
/// Routine operational changes are deliberately left out because the shipment's tracking history already records them
/// with who, where and when (status, custody, delivery and return progress). Repeating them here would bury the changes
/// an auditor looks for.
/// </para>
/// </summary>
internal sealed class AuditRule
{
    public required string EntityType { get; init; }
    /// <summary>A human label for the record (tracking number, invoice number, email…), possibly looked up.</summary>
    public Func<AppDbContext, EntityEntry, CancellationToken, ValueTask<string?>> Label { get; init; } = (_, _, _) => ValueTask.FromResult<string?>(null);
    public Func<EntityEntry, Guid?> Branch { get; init; } = _ => null;
    /// <summary>Never recorded. A change touching only these properties is not audited.</summary>
    public IReadOnlySet<string> Ignored { get; init; } = new HashSet<string>();
    /// <summary>When set, only these properties are audited on update.</summary>
    public IReadOnlySet<string>? Only { get; init; }
    /// <summary>Recorded as "(changed)" or "(set)" without the value.</summary>
    public IReadOnlySet<string> Secret { get; init; } = new HashSet<string>();
    public bool AuditCreate { get; init; } = true;
    /// <summary>Record the initial values on create (configuration records), rather than only that the record was created.</summary>
    public bool ValuesOnCreate { get; init; }
    /// <summary>Optional one-line description, e.g. "Cancelled: customer request".</summary>
    public Func<EntityEntry, string, string?> Summary { get; init; } = (_, _) => null;
}

internal static class AuditRules
{
    private static readonly HashSet<string> CommonIgnored = ["RowVersion", "ConcurrencyStamp", "UpdatedUtc", "UpdatedByUserId", "CreatedUtc"];

    private static HashSet<string> Set(params string[] names) => [.. names];
    private static string? Text(EntityEntry e, string property) => e.Property(property).CurrentValue?.ToString();

    public static readonly IReadOnlyDictionary<Type, AuditRule> ByType = new Dictionary<Type, AuditRule>
    {
        [typeof(Shipment)] = new()
        {
            EntityType = "Shipment",
            Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(Shipment.TrackingNumber))),
            Branch = e => (Guid?)e.Property(nameof(Shipment.BranchId)).CurrentValue,
            // Progress through the network is in the tracking history; edits, transfers and cancellations are audited here.
            Ignored = Set(nameof(Shipment.Status), nameof(Shipment.HeldFromStatus), nameof(Shipment.HandlingBranchId),
                nameof(Shipment.DeliveredUtc), nameof(Shipment.DelayNotifiedUtc), nameof(Shipment.ReturnInitiatedUtc),
                nameof(Shipment.ReturnedUtc), nameof(Shipment.ReturnReceivedBy), nameof(Shipment.ReturnReason),
                nameof(Shipment.BookedUtc), nameof(Shipment.CreatedByUserId)),
            Summary = (e, action) => action == "Created" ? "Shipment booked"
                : Changed(e, nameof(Shipment.CancelledUtc)) && e.Property(nameof(Shipment.CancelledUtc)).CurrentValue is not null
                    ? "Cancelled: " + Text(e, nameof(Shipment.CancellationReason)) : null,
        },
        [typeof(ShipmentCharge)] = new()
        {
            EntityType = "ShipmentCharge",
            Label = (db, e, ct) => ShipmentNumberAsync(db, (Guid)e.Property(nameof(ShipmentCharge.ShipmentId)).CurrentValue!, ct),
            // Prices recalculated from the rate card are not audited; manual adjustments are.
            AuditCreate = false,
            Only = Set(nameof(ShipmentCharge.AdditionalCharges), nameof(ShipmentCharge.AdditionalChargesNote),
                nameof(ShipmentCharge.Discount), nameof(ShipmentCharge.DiscountReason)),
            Summary = (_, _) => "Manual charge adjustment",
        },
        [typeof(AppUser)] = new()
        {
            EntityType = "StaffAccount",
            Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(AppUser.Email))),
            Branch = e => (Guid?)e.Property(nameof(AppUser.BranchId)).CurrentValue,
            Ignored = Set(nameof(AppUser.AccessFailedCount), nameof(AppUser.SecurityStamp), nameof(AppUser.NormalizedEmail),
                nameof(AppUser.NormalizedUserName), nameof(AppUser.ThemePreference)),
            Secret = Set(nameof(AppUser.PasswordHash)),
            ValuesOnCreate = true,
            Summary = (e, action) => action == "Updated" && Changed(e, nameof(AppUser.LockoutEnd))
                ? e.Property(nameof(AppUser.LockoutEnd)).CurrentValue is DateTimeOffset end && end > DateTimeOffset.UtcNow ? "Account locked" : "Account unlocked"
                : action == "Updated" && Changed(e, nameof(AppUser.PasswordHash)) ? "Password changed" : null,
        },
        [typeof(IdentityUserRole<string>)] = new()
        {
            EntityType = "RoleAssignment",
            Label = RoleAssignmentLabelAsync,
            Summary = (_, action) => action == "Created" ? "Role granted" : action == "Deleted" ? "Role removed" : null,
        },
        [typeof(Branch)] = new()
        {
            EntityType = "Branch",
            Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(Branch.Code))),
            Branch = e => (Guid)e.Property(nameof(Branch.Id)).CurrentValue!,
            ValuesOnCreate = true,
        },
        [typeof(Country)] = new() { EntityType = "Country", Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(Country.Name))), ValuesOnCreate = true },
        [typeof(State)] = new() { EntityType = "State", Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(State.Name))), ValuesOnCreate = true },
        [typeof(City)] = new() { EntityType = "City", Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(City.Name))), ValuesOnCreate = true },
        [typeof(RateCard)] = new()
        {
            EntityType = "RateCard",
            Label = (_, e, _) => ValueTask.FromResult<string?>($"{Text(e, nameof(RateCard.ServiceType))} / {Text(e, nameof(RateCard.Zone))}"),
            ValuesOnCreate = true,
        },
        [typeof(BillingSettings)] = new()
        {
            EntityType = "BillingSettings",
            Label = (_, _, _) => ValueTask.FromResult<string?>("Pricing and tax settings"),
            ValuesOnCreate = true,
        },
        [typeof(Invoice)] = new()
        {
            EntityType = "Invoice",
            Label = (_, e, _) => ValueTask.FromResult(Text(e, nameof(Invoice.Number))),
            Branch = e => (Guid)e.Property(nameof(Invoice.BranchId)).CurrentValue!,
            Only = Set(nameof(Invoice.Status), nameof(Invoice.DueDate), nameof(Invoice.Notes), nameof(Invoice.VoidReason)),
            Summary = (e, action) => action == "Created"
                ? $"Invoice issued for {Convert.ToDecimal(e.Property(nameof(Invoice.Total)).CurrentValue).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture)}"
                : Changed(e, nameof(Invoice.VoidReason)) ? "Invoice voided: " + Text(e, nameof(Invoice.VoidReason)) : null,
        },
        [typeof(InvoicePayment)] = new()
        {
            EntityType = "InvoicePayment",
            Label = (db, e, ct) => InvoiceNumberAsync(db, (Guid)e.Property(nameof(InvoicePayment.InvoiceId)).CurrentValue!, ct),
            ValuesOnCreate = true,
            Summary = (e, action) => action == "Created" ? Text(e, nameof(InvoicePayment.Kind)) + " recorded" : null,
        },
        [typeof(CodCollection)] = new()
        {
            EntityType = "CodCollection",
            Label = (db, e, ct) => ShipmentNumberAsync(db, (Guid)e.Property(nameof(CodCollection.ShipmentId)).CurrentValue!, ct),
            Branch = e => (Guid?)e.Property(nameof(CodCollection.BranchId)).CurrentValue,
            ValuesOnCreate = true,
        },
        [typeof(Customer)] = new()
        {
            EntityType = "Customer",
            Label = (_, e, _) => ValueTask.FromResult<string?>($"{Text(e, nameof(Customer.Code))} {Text(e, nameof(Customer.Name))}"),
            Branch = e => (Guid?)e.Property(nameof(Customer.HomeBranchId)).CurrentValue,
            // Contact details and addresses are in the account's own activity history; money and access terms are audited here.
            Only = Set(nameof(Customer.CreditLimit), nameof(Customer.PaymentTermsDays), nameof(Customer.FreightDiscountPercent),
                nameof(Customer.Status), nameof(Customer.StatusReason), nameof(Customer.HomeBranchId), nameof(Customer.TaxId)),
            Summary = (e, action) => action == "Created" ? "Customer account opened"
                : Changed(e, nameof(Customer.Status)) ? "Account status: " + Text(e, nameof(Customer.Status))
                : Changed(e, nameof(Customer.CreditLimit)) || Changed(e, nameof(Customer.PaymentTermsDays)) || Changed(e, nameof(Customer.FreightDiscountPercent))
                    ? "Credit terms changed" : null,
        },
        [typeof(CustomerRate)] = new()
        {
            EntityType = "CustomerRate",
            Label = CustomerRateLabelAsync,
            ValuesOnCreate = true,
        },
        [typeof(NotificationTemplate)] = new()
        {
            EntityType = "NotificationTemplate",
            Label = (_, e, _) => ValueTask.FromResult<string?>($"{Text(e, nameof(NotificationTemplate.Event))} / {Text(e, nameof(NotificationTemplate.Channel))}"),
        },
    };

    /// <summary>
    /// True only when the value really changed. Identity's user store calls DbContext.Update, which flags every column as
    /// modified even when nothing changed, so IsModified alone is not enough.
    /// </summary>
    public static bool Changed(PropertyEntry p) => p.IsModified && !Equals(p.OriginalValue, p.CurrentValue);
    public static bool Changed(EntityEntry e, string property) => Changed(e.Property(property));

    public static bool IsIgnored(AuditRule rule, string property) => CommonIgnored.Contains(property) || rule.Ignored.Contains(property);

    private static async ValueTask<string?> ShipmentNumberAsync(AppDbContext db, Guid shipmentId, CancellationToken ct) =>
        db.Shipments.Local.FirstOrDefault(s => s.Id == shipmentId)?.TrackingNumber
        ?? await db.Shipments.AsNoTracking().Where(s => s.Id == shipmentId).Select(s => s.TrackingNumber).FirstOrDefaultAsync(ct);

    private static async ValueTask<string?> InvoiceNumberAsync(AppDbContext db, Guid invoiceId, CancellationToken ct) =>
        db.Invoices.Local.FirstOrDefault(i => i.Id == invoiceId)?.Number
        ?? await db.Invoices.AsNoTracking().Where(i => i.Id == invoiceId).Select(i => i.Number).FirstOrDefaultAsync(ct);

    private static async ValueTask<string?> CustomerRateLabelAsync(AppDbContext db, EntityEntry e, CancellationToken ct)
    {
        var customerId = (Guid)e.Property(nameof(CustomerRate.CustomerId)).CurrentValue!;
        var code = db.Customers.Local.FirstOrDefault(c => c.Id == customerId)?.Code
            ?? await db.Customers.AsNoTracking().Where(c => c.Id == customerId).Select(c => c.Code).FirstOrDefaultAsync(ct);
        return $"{code} {Text(e, nameof(CustomerRate.ServiceType))} / {Text(e, nameof(CustomerRate.Zone))}";
    }

    private static async ValueTask<string?> RoleAssignmentLabelAsync(AppDbContext db, EntityEntry e, CancellationToken ct)
    {
        var userId = (string)e.Property(nameof(IdentityUserRole<string>.UserId)).CurrentValue!;
        var roleId = (string)e.Property(nameof(IdentityUserRole<string>.RoleId)).CurrentValue!;
        var email = db.Users.Local.FirstOrDefault(u => u.Id == userId)?.Email
            ?? await db.Users.AsNoTracking().Where(u => u.Id == userId).Select(u => u.Email).FirstOrDefaultAsync(ct);
        var role = db.Roles.Local.FirstOrDefault(r => r.Id == roleId)?.Name
            ?? await db.Roles.AsNoTracking().Where(r => r.Id == roleId).Select(r => r.Name).FirstOrDefaultAsync(ct);
        return $"{email ?? userId} → {role ?? roleId}";
    }
}
