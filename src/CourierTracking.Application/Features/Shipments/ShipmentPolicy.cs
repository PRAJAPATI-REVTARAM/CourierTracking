using CourierTracking.Domain;
using Microsoft.Extensions.Options;

namespace CourierTracking.Application.Features.Shipments;

/// <summary>Configurable shipment business rules (section "ShipmentRules").</summary>
public sealed class ShipmentRulesOptions
{
    public const string SectionName = "ShipmentRules";

    public static readonly string[] DefaultEditableStatuses = [nameof(ShipmentStatus.Booked), nameof(ShipmentStatus.PickupScheduled), nameof(ShipmentStatus.PickupFailed)];
    public static readonly string[] DefaultCancellableStatuses = [nameof(ShipmentStatus.Booked), nameof(ShipmentStatus.PickupScheduled), nameof(ShipmentStatus.PickupFailed), nameof(ShipmentStatus.PickedUp)];

    // No initial values: the configuration binder appends array items to existing ones, so defaults are applied when unset.

    /// <summary>Statuses in which booking details may be edited (default: before pickup). Any non-terminal status is allowed; the route only changes before pickup.</summary>
    public string[]? EditableStatuses { get; set; }

    /// <summary>Statuses in which a shipment may be cancelled (default: before pickup and just after it). Must be within those statuses.</summary>
    public string[]? CancellableStatuses { get; set; }

    /// <summary>Volumetric divisor (cm³ per kg). 5000 is common for express couriers; some carriers use 4000 or 6000.</summary>
    public decimal VolumetricDivisor { get; set; } = 5000m;

    /// <summary>Chargeable weight is rounded up to this increment. 0 disables rounding.</summary>
    public decimal ChargeableWeightIncrementKg { get; set; } = 0.5m;
}

/// <summary>Rejects configurations that would let the policy widen what the domain transition table allows.</summary>
public sealed class ShipmentRulesOptionsValidator : IValidateOptions<ShipmentRulesOptions>
{
    public ValidateOptionsResult Validate(string? name, ShipmentRulesOptions options)
    {
        var errors = new List<string>();
        Check(Effective(options.EditableStatuses, ShipmentRulesOptions.DefaultEditableStatuses), ShipmentLifecycle.EditableAtMost, nameof(options.EditableStatuses), errors);
        Check(Effective(options.CancellableStatuses, ShipmentRulesOptions.DefaultCancellableStatuses), ShipmentLifecycle.CancellableByTransition, nameof(options.CancellableStatuses), errors);
        if (options.VolumetricDivisor is < 1000m or > 10000m) errors.Add("ShipmentRules:VolumetricDivisor must be between 1000 and 10000.");
        if (options.ChargeableWeightIncrementKg is < 0m or > 5m) errors.Add("ShipmentRules:ChargeableWeightIncrementKg must be between 0 and 5.");
        return errors.Count == 0 ? ValidateOptionsResult.Success : ValidateOptionsResult.Fail(errors);
    }

    internal static string[] Effective(string[]? configured, string[] defaults) => configured is { Length: > 0 } ? configured : defaults;

    private static void Check(string[]? values, IReadOnlySet<ShipmentStatus> allowed, string setting, List<string> errors)
    {
        foreach (var value in values ?? [])
        {
            if (!Enum.TryParse<ShipmentStatus>(value, ignoreCase: true, out var status) || !Enum.IsDefined(status))
                errors.Add($"ShipmentRules:{setting} contains an unknown status '{value}'.");
            else if (!allowed.Contains(status))
                errors.Add($"ShipmentRules:{setting} cannot include {status}. Allowed: {string.Join(", ", allowed)}.");
        }
    }
}

/// <summary>The configured rules in ready-to-use form.</summary>
public sealed class ShipmentPolicy
{
    public ShipmentPolicy(IOptions<ShipmentRulesOptions> options)
    {
        var o = options.Value;
        Editable = Parse(ShipmentRulesOptionsValidator.Effective(o.EditableStatuses, ShipmentRulesOptions.DefaultEditableStatuses));
        Cancellable = Parse(ShipmentRulesOptionsValidator.Effective(o.CancellableStatuses, ShipmentRulesOptions.DefaultCancellableStatuses));
        Weights = new WeightRules(o.VolumetricDivisor, o.ChargeableWeightIncrementKg);
    }

    public IReadOnlySet<ShipmentStatus> Editable { get; }
    public IReadOnlySet<ShipmentStatus> Cancellable { get; }
    public WeightRules Weights { get; }

    public bool CanEdit(ShipmentStatus status) => !ShipmentLifecycle.IsTerminal(status) && Editable.Contains(status);
    public bool CanEditRoute(ShipmentStatus status) => CanEdit(status) && ShipmentLifecycle.IsBeforePickup(status);
    public bool CanCancel(ShipmentStatus status) => !ShipmentLifecycle.IsTerminal(status) && Cancellable.Contains(status);

    /// <summary>A shipment is delayed when it is still active after its expected delivery date.</summary>
    public static bool IsDelayed(ShipmentStatus status, DateOnly? expected, DateOnly today) =>
        !ShipmentLifecycle.IsTerminal(status) && expected.HasValue && expected.Value < today;

    private static HashSet<ShipmentStatus> Parse(IEnumerable<string>? values) =>
        (values ?? []).Select(v => Enum.Parse<ShipmentStatus>(v, ignoreCase: true)).ToHashSet();
}
