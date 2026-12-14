namespace CourierTracking.Domain;

public enum ShipmentType { Parcel, Document }

public enum ServiceType { Economy, Standard, Express, SameDay }

public enum TransportMode { Surface, Air, Rail }

public enum PackageType { Box, Envelope, Bag, Pallet, Other }

public enum PaymentMode { Prepaid, CashOnDelivery, ToPay }

public enum BranchType { Branch, Hub, HeadOffice }

/// <summary>A business rule was violated by the requested operation (for example an invalid status change). Maps to HTTP 409.</summary>
public class BusinessRuleException : InvalidOperationException
{
    public BusinessRuleException(string message) : base(message) { }
    public BusinessRuleException(string message, Exception innerException) : base(message, innerException) { }
}

/// <summary>Input that can never form a valid shipment (for example a negative weight). Maps to HTTP 400.</summary>
public sealed class DomainValidationException(string message) : ArgumentException(message);

/// <summary>Sender or receiver contact. The party's city is the shipment's origin or destination city.</summary>
public sealed record ContactDetails
{
    public string Name { get; init; } = "";
    public string? Company { get; init; }
    public string Mobile { get; init; } = "";
    public string? Email { get; init; }
    public string AddressLine1 { get; init; } = "";
    public string? AddressLine2 { get; init; }
    public string PostalCode { get; init; } = "";

    public static ContactDetails Create(string name, string? company, string mobile, string? email,
        string addressLine1, string? addressLine2, string postalCode)
    {
        if (string.IsNullOrWhiteSpace(name)) throw new DomainValidationException("A contact name is required.");
        return new ContactDetails
        {
            Name = name.Trim(),
            Company = Clean(company),
            Mobile = mobile?.Trim() ?? "",
            Email = Clean(email),
            AddressLine1 = addressLine1?.Trim() ?? "",
            AddressLine2 = Clean(addressLine2),
            PostalCode = postalCode?.Trim() ?? "",
        };
    }

    /// <summary>Contact with a name only, for records created before full contact capture existed.</summary>
    public static ContactDetails NameOnly(string name) => Create(name, null, "", null, "", null, "");

    internal static string? Clean(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Volumetric and chargeable weight rules. Volumetric weight = L × W × H (cm) × pieces ÷ divisor;
/// chargeable weight = the greater of actual and volumetric weight, rounded up to the billing increment.
/// </summary>
public sealed record WeightRules(decimal VolumetricDivisor, decimal RoundingIncrementKg)
{
    public static WeightRules Standard { get; } = new(5000m, 0.5m);

    public decimal Volumetric(decimal lengthCm, decimal widthCm, decimal heightCm, int pieces)
    {
        if (VolumetricDivisor <= 0) throw new DomainValidationException("The volumetric divisor must be positive.");
        return Math.Round(lengthCm * widthCm * heightCm * pieces / VolumetricDivisor, 3, MidpointRounding.AwayFromZero);
    }

    public decimal Chargeable(decimal actualKg, decimal volumetricKg)
    {
        var weight = Math.Max(actualKg, volumetricKg);
        if (RoundingIncrementKg <= 0) return Math.Round(weight, 3, MidpointRounding.AwayFromZero);
        return Math.Ceiling(weight / RoundingIncrementKg) * RoundingIncrementKg;
    }
}

/// <summary>Package information. Dimensions describe one piece; all pieces of a shipment are assumed identical.</summary>
public sealed record PackageDetails
{
    public PackageType Type { get; init; } = PackageType.Box;
    public string? Description { get; init; }
    public int Count { get; init; } = 1;
    public decimal ActualWeightKg { get; init; }
    public decimal? LengthCm { get; init; }
    public decimal? WidthCm { get; init; }
    public decimal? HeightCm { get; init; }
    public decimal VolumetricWeightKg { get; init; }
    public decimal ChargeableWeightKg { get; init; }
    public decimal DeclaredValue { get; init; }
    public bool IsFragile { get; init; }
    public string? SpecialInstructions { get; init; }

    public static PackageDetails Default { get; } = new();

    public static PackageDetails Create(PackageType type, string? description, int count, decimal actualWeightKg,
        decimal? lengthCm, decimal? widthCm, decimal? heightCm, decimal declaredValue, bool isFragile,
        string? specialInstructions, WeightRules rules)
    {
        if (count < 1) throw new DomainValidationException("A shipment must contain at least one package.");
        if (actualWeightKg <= 0) throw new DomainValidationException("Actual weight must be greater than zero.");
        if (declaredValue < 0) throw new DomainValidationException("Declared value cannot be negative.");

        var dimensions = new[] { lengthCm, widthCm, heightCm };
        var supplied = dimensions.Count(x => x.HasValue);
        if (supplied is not (0 or 3)) throw new DomainValidationException("Enter length, width and height together, or leave all three empty.");
        if (dimensions.Any(x => x <= 0)) throw new DomainValidationException("Package dimensions must be greater than zero.");

        var volumetric = supplied == 3 ? rules.Volumetric(lengthCm!.Value, widthCm!.Value, heightCm!.Value, count) : 0m;
        return new PackageDetails
        {
            Type = type,
            Description = ContactDetails.Clean(description),
            Count = count,
            ActualWeightKg = actualWeightKg,
            LengthCm = lengthCm,
            WidthCm = widthCm,
            HeightCm = heightCm,
            VolumetricWeightKg = volumetric,
            ChargeableWeightKg = rules.Chargeable(actualWeightKg, volumetric),
            DeclaredValue = declaredValue,
            IsFragile = isFragile,
            SpecialInstructions = ContactDetails.Clean(specialInstructions),
        };
    }
}

/// <summary>Origin and destination as display text plus the location-master city ids they came from.</summary>
public sealed record ShipmentRoute(string OriginCity, string DestinationCity, Guid? OriginCityId, Guid? DestinationCityId);

/// <summary>Everything an operator enters for a booking or an edit (branch and creator are supplied separately).</summary>
public sealed record ShipmentDetailsInput(
    ShipmentType ShipmentType,
    ServiceType ServiceType,
    TransportMode TransportMode,
    string? ReferenceNumber,
    DateOnly? ExpectedDeliveryDate,
    ContactDetails Sender,
    ContactDetails Receiver,
    ShipmentRoute Route,
    PackageDetails Package,
    PaymentMode PaymentMode,
    decimal CodAmount);

/// <summary>The transition table and status groupings that every configurable policy must stay within.</summary>
public static class ShipmentLifecycle
{
    private static readonly Dictionary<ShipmentStatus, ShipmentStatus[]> Transitions = new()
    {
        [ShipmentStatus.Booked] = [ShipmentStatus.PickupScheduled, ShipmentStatus.PickedUp, ShipmentStatus.PickupFailed, ShipmentStatus.Cancelled],
        [ShipmentStatus.PickupScheduled] = [ShipmentStatus.PickedUp, ShipmentStatus.PickupFailed, ShipmentStatus.Cancelled],
        [ShipmentStatus.PickupFailed] = [ShipmentStatus.PickupScheduled, ShipmentStatus.PickedUp, ShipmentStatus.Cancelled],
        [ShipmentStatus.PickedUp] = [ShipmentStatus.ReceivedAtOrigin, ShipmentStatus.InTransit, ShipmentStatus.Cancelled, ShipmentStatus.ReturnInitiated],
        [ShipmentStatus.ReceivedAtOrigin] = [ShipmentStatus.InTransit, ShipmentStatus.ReturnInitiated],
        [ShipmentStatus.InTransit] = [ShipmentStatus.ArrivedAtDestination, ShipmentStatus.OutForDelivery, ShipmentStatus.ReturnInitiated],
        [ShipmentStatus.ArrivedAtDestination] = [ShipmentStatus.OutForDelivery, ShipmentStatus.InTransit, ShipmentStatus.ReturnInitiated],
        [ShipmentStatus.OutForDelivery] = [ShipmentStatus.Delivered, ShipmentStatus.DeliveryFailed],
        [ShipmentStatus.DeliveryFailed] = [ShipmentStatus.OutForDelivery, ShipmentStatus.ReturnInitiated],
        [ShipmentStatus.ReturnInitiated] = [ShipmentStatus.Returned],
    };

    /// <summary>Whether the table allows moving directly from <paramref name="from"/> to <paramref name="to"/>. Exception statuses are entered and left through their own operations.</summary>
    public static bool CanTransition(ShipmentStatus from, ShipmentStatus to) =>
        Transitions.TryGetValue(from, out var next) && next.Contains(to);

    public static bool IsTerminal(ShipmentStatus status) =>
        status is ShipmentStatus.Delivered or ShipmentStatus.Cancelled or ShipmentStatus.Returned;

    /// <summary>Exception statuses that pause the journey until resumed.</summary>
    public static bool IsHold(ShipmentStatus status) =>
        status is ShipmentStatus.OnHold or ShipmentStatus.AddressIssue or ShipmentStatus.Damaged or ShipmentStatus.Lost;

    public static IReadOnlyList<ShipmentStatus> HoldStatuses { get; } = [ShipmentStatus.OnHold, ShipmentStatus.AddressIssue, ShipmentStatus.Damaged, ShipmentStatus.Lost];

    /// <summary>Booking not yet collected from the sender.</summary>
    public static bool IsBeforePickup(ShipmentStatus status) =>
        status is ShipmentStatus.Booked or ShipmentStatus.PickupScheduled or ShipmentStatus.PickupFailed;

    /// <summary>Targets that have their own operation with extra rules, so the generic move refuses them.</summary>
    public static bool HasDedicatedOperation(ShipmentStatus status) =>
        status is ShipmentStatus.PickupScheduled or ShipmentStatus.PickupFailed or ShipmentStatus.OutForDelivery or ShipmentStatus.Delivered
            or ShipmentStatus.DeliveryFailed or ShipmentStatus.Cancelled or ShipmentStatus.ReturnInitiated or ShipmentStatus.Returned
            || IsHold(status);

    /// <summary>Statuses from which the transition table permits cancellation.</summary>
    public static IReadOnlySet<ShipmentStatus> CancellableByTransition { get; } =
        Transitions.Where(t => t.Value.Contains(ShipmentStatus.Cancelled)).Select(t => t.Key).ToHashSet();

    /// <summary>Statuses in which details may ever be edited (any non-terminal status).</summary>
    public static IReadOnlySet<ShipmentStatus> EditableAtMost { get; } =
        Enum.GetValues<ShipmentStatus>().Where(s => !IsTerminal(s)).ToHashSet();

    /// <summary>Plain-language status name for messages.</summary>
    public static string Describe(ShipmentStatus status) => status switch
    {
        ShipmentStatus.PickupScheduled => "pickup scheduled",
        ShipmentStatus.PickupFailed => "pickup failed",
        ShipmentStatus.PickedUp => "picked up",
        ShipmentStatus.ReceivedAtOrigin => "received at origin hub",
        ShipmentStatus.InTransit => "in transit",
        ShipmentStatus.ArrivedAtDestination => "arrived at destination",
        ShipmentStatus.OutForDelivery => "out for delivery",
        ShipmentStatus.DeliveryFailed => "delivery failed",
        ShipmentStatus.OnHold => "on hold",
        ShipmentStatus.AddressIssue => "address issue",
        ShipmentStatus.ReturnInitiated => "being returned",
        ShipmentStatus.Returned => "returned to sender",
        _ => status.ToString().ToLowerInvariant(),
    };
}
