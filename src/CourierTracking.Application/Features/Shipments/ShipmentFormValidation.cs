using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using FluentValidation;

namespace CourierTracking.Application.Features.Shipments;

public static class FieldLimits
{
    public const int Name = 160;
    public const int Company = 160;
    public const int Email = 256;
    public const int AddressLine = 200;
    public const int PostalCode = 12;
    public const int Mobile = 20;
    public const int Reference = 50;
    public const int PackageDescription = 250;
    public const int SpecialInstructions = 500;
    public const decimal MaxWeightKg = 10_000m;
    public const decimal MaxDimensionCm = 1_000m;
    public const decimal MaxMoney = 100_000_000m;
    public const int MaxPackages = 999;

    /// <summary>Digits with optional leading +, spaces and hyphens: 7–20 characters.</summary>
    public const string MobilePattern = @"^\+?[0-9][0-9 \-]{6,18}$";
    /// <summary>Letters, digits, spaces and hyphens: 3–12 characters (covers Indian PIN codes and most international formats).</summary>
    public const string PostalCodePattern = @"^[A-Za-z0-9][A-Za-z0-9 \-]{2,11}$";
}

public sealed class ContactDtoValidator : AbstractValidator<ContactDto>
{
    public ContactDtoValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter a name.").MaximumLength(FieldLimits.Name);
        RuleFor(x => x.Company).MaximumLength(FieldLimits.Company);
        RuleFor(x => x.Mobile).NotEmpty().WithMessage("Enter a mobile number.")
            .Matches(FieldLimits.MobilePattern).WithMessage("Enter a valid mobile number (digits, optional +, spaces or hyphens).");
        RuleFor(x => x.Email).MaximumLength(FieldLimits.Email)
            .EmailAddress().WithMessage("Enter a valid email address.").When(x => !string.IsNullOrWhiteSpace(x.Email));
        RuleFor(x => x.AddressLine1).NotEmpty().WithMessage("Enter address line 1.").MaximumLength(FieldLimits.AddressLine);
        RuleFor(x => x.AddressLine2).MaximumLength(FieldLimits.AddressLine);
        RuleFor(x => x.PostalCode).NotEmpty().WithMessage("Enter a postal code.")
            .Matches(FieldLimits.PostalCodePattern).WithMessage("Enter a valid postal code.");
    }
}

public sealed class PackageDtoValidator : AbstractValidator<PackageDto>
{
    public PackageDtoValidator()
    {
        RuleFor(x => x.PackageType).Must(ShipmentFormValidator.IsDefined<PackageType>).WithMessage("Select a package type.");
        RuleFor(x => x.Description).MaximumLength(FieldLimits.PackageDescription);
        RuleFor(x => x.Count).InclusiveBetween(1, FieldLimits.MaxPackages).WithMessage($"Number of packages must be between 1 and {FieldLimits.MaxPackages}.");
        RuleFor(x => x.ActualWeightKg).GreaterThan(0).WithMessage("Actual weight must be greater than zero.")
            .LessThanOrEqualTo(FieldLimits.MaxWeightKg).PrecisionScale(10, 3, ignoreTrailingZeros: true);
        RuleFor(x => x.DeclaredValue).GreaterThanOrEqualTo(0).LessThanOrEqualTo(FieldLimits.MaxMoney).PrecisionScale(18, 2, ignoreTrailingZeros: true);
        RuleFor(x => x.SpecialInstructions).MaximumLength(FieldLimits.SpecialInstructions);
        RuleFor(x => x).Must(x => new[] { x.LengthCm, x.WidthCm, x.HeightCm }.Count(v => v.HasValue) is 0 or 3)
            .WithName("Dimensions").WithMessage("Enter length, width and height together, or leave all three empty.");
        foreach (var (selector, label) in new (System.Linq.Expressions.Expression<Func<PackageDto, decimal?>>, string)[]
                 { (x => x.LengthCm, "Length"), (x => x.WidthCm, "Width"), (x => x.HeightCm, "Height") })
        {
            RuleFor(selector).GreaterThan(0).LessThanOrEqualTo(FieldLimits.MaxDimensionCm)
                .PrecisionScale(8, 2, ignoreTrailingZeros: true).WithName(label);
        }
    }
}

/// <summary>Structural validation of the shipment form. Rules that need the database (cities, branches) are checked by the endpoint.</summary>
public sealed class ShipmentFormValidator : AbstractValidator<ShipmentFormRequest>
{
    public ShipmentFormValidator()
    {
        RuleFor(x => x.ShipmentType).Must(IsDefined<ShipmentType>).WithMessage("Select a shipment type.");
        RuleFor(x => x.ServiceType).Must(IsDefined<ServiceType>).WithMessage("Select a service type.");
        RuleFor(x => x.TransportMode).Must(IsDefined<TransportMode>).WithMessage("Select a transport mode.");
        RuleFor(x => x.ReferenceNumber).MaximumLength(FieldLimits.Reference);
        RuleFor(x => x.OriginCityId).NotEmpty().WithMessage("Select the origin city.");
        RuleFor(x => x.DestinationCityId).NotEmpty().WithMessage("Select the destination city.");
        RuleFor(x => x.Sender).NotNull().SetValidator(new ContactDtoValidator());
        RuleFor(x => x.Receiver).NotNull().SetValidator(new ContactDtoValidator());
        RuleFor(x => x.Package).NotNull().SetValidator(new PackageDtoValidator());
        RuleFor(x => x.PaymentMode).Must(IsDefined<PaymentMode>).WithMessage("Select a payment mode.");
        RuleFor(x => x.CodAmount).GreaterThan(0).WithMessage("Enter the amount to collect on delivery.")
            .LessThanOrEqualTo(FieldLimits.MaxMoney).PrecisionScale(18, 2, ignoreTrailingZeros: true)
            .When(x => Is(x.PaymentMode, PaymentMode.CashOnDelivery));
        RuleFor(x => x.CodAmount).Equal(0).WithMessage("A COD amount can only be entered for cash-on-delivery shipments.")
            .When(x => IsDefined<PaymentMode>(x.PaymentMode) && !Is(x.PaymentMode, PaymentMode.CashOnDelivery));
    }

    internal static bool IsDefined<TEnum>(string? value) where TEnum : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && !char.IsDigit(value.Trim()[0]) &&
        Enum.TryParse<TEnum>(value, ignoreCase: true, out var parsed) && Enum.IsDefined(parsed);

    private static bool Is(string? value, PaymentMode mode) =>
        Enum.TryParse<PaymentMode>(value, ignoreCase: true, out var parsed) && parsed == mode;
}

/// <summary>Maps a validated form to the domain input.</summary>
public static class ShipmentFormMapper
{
    public static ShipmentDetailsInput ToDomain(ShipmentFormRequest r, ShipmentRoute route, WeightRules weights) => new(
        Parse<ShipmentType>(r.ShipmentType), Parse<ServiceType>(r.ServiceType), Parse<TransportMode>(r.TransportMode),
        r.ReferenceNumber, r.ExpectedDeliveryDate, ToDomain(r.Sender), ToDomain(r.Receiver), route,
        PackageDetails.Create(Parse<PackageType>(r.Package.PackageType), r.Package.Description, r.Package.Count, r.Package.ActualWeightKg,
            r.Package.LengthCm, r.Package.WidthCm, r.Package.HeightCm, r.Package.DeclaredValue, r.Package.IsFragile, r.Package.SpecialInstructions, weights),
        Parse<PaymentMode>(r.PaymentMode), r.CodAmount);

    public static ContactDetails ToDomain(ContactDto c) =>
        ContactDetails.Create(c.Name, c.Company, c.Mobile, c.Email, c.AddressLine1, c.AddressLine2, c.PostalCode);

    public static ContactDto ToDto(ContactDetails c) => new(c.Name, c.Company, c.Mobile, c.Email, c.AddressLine1, c.AddressLine2, c.PostalCode);

    public static PackageDetailsDto ToDto(PackageDetails p) => new(p.Type.ToString(), p.Description, p.Count, p.ActualWeightKg,
        p.LengthCm, p.WidthCm, p.HeightCm, p.VolumetricWeightKg, p.ChargeableWeightKg, p.DeclaredValue, p.IsFragile, p.SpecialInstructions);

    private static TEnum Parse<TEnum>(string value) where TEnum : struct, Enum => Enum.Parse<TEnum>(value, ignoreCase: true);
}
