using CourierTracking.Application.Features.Shipments;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using FluentValidation;

namespace CourierTracking.Application.Features.Organization;

public static class BranchLimits
{
    public const int Code = 20;
    public const int Name = 120;
    public const int Address = 300;
    public const int ContactNumber = 20;
    public const int OperatingHours = 100;
    /// <summary>Upper-case letters, digits and hyphens, starting with a letter or digit (for example GGN-HQ).</summary>
    public const string CodePattern = @"^[A-Za-z0-9][A-Za-z0-9\-]{1,19}$";
}

public sealed class CreateBranchValidator : AbstractValidator<CreateBranchRequest>
{
    public CreateBranchValidator()
    {
        RuleFor(x => x.Code).NotEmpty().WithMessage("Enter a branch code.")
            .Matches(BranchLimits.CodePattern).WithMessage("Branch code: 2–20 letters, digits or hyphens, for example GGN-HQ.");
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter a branch name.").MaximumLength(BranchLimits.Name);
        RuleFor(x => x.CityId).NotEmpty().WithMessage("Select the branch city.");
        RuleFor(x => x.Address).NotEmpty().WithMessage("Enter the branch address.").MaximumLength(BranchLimits.Address);
        RuleFor(x => x.Type).Must(ShipmentFormValidator.IsDefined<BranchType>).WithMessage("Select a branch type.");
        RuleFor(x => x.PostalCode).Matches(FieldLimits.PostalCodePattern).WithMessage("Enter a valid postal code.").When(x => !string.IsNullOrWhiteSpace(x.PostalCode));
        RuleFor(x => x.ContactNumber).Matches(FieldLimits.MobilePattern).WithMessage("Enter a valid contact number.").When(x => !string.IsNullOrWhiteSpace(x.ContactNumber));
        RuleFor(x => x.OperatingHours).MaximumLength(BranchLimits.OperatingHours);
    }
}

public sealed class UpdateBranchValidator : AbstractValidator<UpdateBranchRequest>
{
    public UpdateBranchValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter a branch name.").MaximumLength(BranchLimits.Name);
        RuleFor(x => x.CityId).NotEmpty().WithMessage("Select the branch city.");
        RuleFor(x => x.Address).NotEmpty().WithMessage("Enter the branch address.").MaximumLength(BranchLimits.Address);
        RuleFor(x => x.Type).Must(ShipmentFormValidator.IsDefined<BranchType>).WithMessage("Select a branch type.");
        RuleFor(x => x.PostalCode).Matches(FieldLimits.PostalCodePattern).WithMessage("Enter a valid postal code.").When(x => !string.IsNullOrWhiteSpace(x.PostalCode));
        RuleFor(x => x.ContactNumber).Matches(FieldLimits.MobilePattern).WithMessage("Enter a valid contact number.").When(x => !string.IsNullOrWhiteSpace(x.ContactNumber));
        RuleFor(x => x.OperatingHours).MaximumLength(BranchLimits.OperatingHours);
    }
}

public sealed class CreateStaffValidator : AbstractValidator<CreateStaffRequest>
{
    public CreateStaffValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter the staff member's name.").MaximumLength(FieldLimits.Name);
        RuleFor(x => x.Email).NotEmpty().EmailAddress().WithMessage("Enter a valid email address.").MaximumLength(FieldLimits.Email);
        RuleFor(x => x.Password).NotEmpty().WithMessage("Enter a temporary password.");
        RuleFor(x => x.Role).Must(r => StaffRoles.Assignable.Contains(r)).WithMessage("Select Branch Manager, Staff or Delivery Agent.");
        RuleFor(x => x.BranchId).NotEmpty().WithMessage("Select a branch.");
    }
}

public sealed class UpdateStaffValidator : AbstractValidator<UpdateStaffRequest>
{
    public UpdateStaffValidator()
    {
        RuleFor(x => x.Name).NotEmpty().WithMessage("Enter the staff member's name.").MaximumLength(FieldLimits.Name);
        RuleFor(x => x.Role).Must(r => StaffRoles.Assignable.Contains(r)).WithMessage("Select Branch Manager, Staff or Delivery Agent.");
        RuleFor(x => x.BranchId).NotEmpty().WithMessage("Select a branch.");
    }
}
