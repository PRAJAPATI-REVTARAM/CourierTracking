namespace CourierTracking.Contracts.Api;

// ---------------------------------------------------------------- Phase 11: customer accounts

public static class CustomerTypes
{
    public const string Individual = "Individual";
    public const string Business = "Business";
}

public static class CustomerStatuses
{
    public const string Active = "Active";
    public const string OnHold = "OnHold";
    public const string Closed = "Closed";
}

public sealed record CustomerListItemDto(
    Guid Id, string Code, string Type, string Name, string? ContactPerson, string Mobile, string? Email, string? City, string? HomeBranchName,
    string Status, decimal CreditLimit, decimal Outstanding, int Shipments, DateTime? LastBookingUtc);

/// <summary>Credit position across all branches. <c>Available</c> is null when the customer has no credit limit (pays as they book).</summary>
public sealed record CustomerCreditDto(
    decimal CreditLimit, int? PaymentTermsDays, int CompanyPaymentTermsDays, decimal FreightDiscountPercent,
    decimal Outstanding, decimal Overdue, int OpenInvoices, decimal Uninvoiced, decimal Exposure, decimal? Available);

/// <summary>Shipment figures within what the caller may see.</summary>
public sealed record CustomerStatsDto(int Shipments, int Open, int Delivered, int Returned, int Cancelled, DateTime? FirstBookingUtc, DateTime? LastBookingUtc);

public sealed record CustomerAddressDto(
    Guid Id, string Label, string? ContactName, string? Mobile, string AddressLine1, string? AddressLine2, Guid? CityId, string City,
    string? StateName, string PostalCode, bool IsDefault);

public sealed record CustomerRateDto(
    Guid Id, string ServiceType, string Zone, string ZoneLabel, decimal BaseWeightKg, decimal BasePrice, decimal AdditionalWeightStepKg,
    decimal AdditionalStepPrice, decimal MinimumCharge, bool IsActive, decimal? StandardBasePrice);

/// <summary>What the caller may change on this customer.</summary>
public sealed record CustomerPermissionsDto(bool EditProfile, bool EditTerms, bool EditPricing, bool ChangeStatus, bool CloseAccount, bool AddNotes, bool Book);

public sealed record CustomerDetailsDto(
    Guid Id, string Code, string Type, string Name, string? ContactPerson, string Mobile, string? Email, string? TaxId, string? Notes,
    Guid? HomeBranchId, string? HomeBranchName, string Status, string? StatusReason, DateTime CreatedUtc, DateTime UpdatedUtc, string RowVersion,
    CustomerCreditDto Credit, CustomerStatsDto Stats, List<CustomerAddressDto> Addresses, List<CustomerRateDto> Rates, CustomerPermissionsDto Can);

/// <summary>One line of a customer's history: account changes and notes, and the bookings, invoices and payments the caller may see.</summary>
public sealed record CustomerActivityDto(DateTime OccurredUtc, string Kind, string Summary, string? UserName, string? Link);

/// <summary>A customer as offered by the booking form's picker, with what the form needs to prefill the sender.</summary>
public sealed record CustomerLookupDto(
    Guid Id, string Code, string Name, string Type, string? ContactPerson, string Mobile, string Status, string? StatusReason,
    bool OnCredit, decimal? AvailableCredit, ContactDto? DefaultSender, Guid? DefaultCityId, string? DefaultCity);

/// <summary>The customer a shipment or invoice belongs to.</summary>
public sealed record CustomerSummaryDto(Guid Id, string Code, string Name, string Status);

/// <param name="Address">Create only: the first (default) address. Later addresses are managed separately.</param>
/// <param name="HomeBranchId">Administrators choose the managing branch (empty for a company-wide account); others always get their own branch.</param>
public sealed record CustomerFormRequest(
    string Type, string Name, string? ContactPerson, string Mobile, string? Email, string? TaxId, string? Notes, Guid? HomeBranchId,
    CustomerAddressRequest? Address = null, string? RowVersion = null);

public sealed record CustomerAddressRequest(
    string? Label, string? ContactName, string? Mobile, string AddressLine1, string? AddressLine2, Guid CityId, string PostalCode, bool IsDefault);

public sealed record CustomerTermsRequest(decimal CreditLimit, int? PaymentTermsDays, decimal FreightDiscountPercent, string? RowVersion);

public sealed record CustomerStatusRequest(string Status, string? Reason, string? RowVersion);

public sealed record CustomerRateRequest(
    string ServiceType, string Zone, decimal BaseWeightKg, decimal BasePrice, decimal AdditionalWeightStepKg, decimal AdditionalStepPrice,
    decimal MinimumCharge, bool IsActive);

public sealed record CustomerNoteRequest(string Text);
