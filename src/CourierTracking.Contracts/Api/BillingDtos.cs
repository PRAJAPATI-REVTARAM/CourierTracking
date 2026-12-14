namespace CourierTracking.Contracts.Api;

// ---------------------------------------------------------------- Settings and rate cards

public sealed record BillingSettingsDto(
    decimal FuelSurchargePercent, decimal CodFeePercent, decimal CodMinimumFee, string TaxName, decimal TaxRatePercent, bool SplitIntraStateTax,
    string SellerName, string? SellerTaxId, string? SellerAddress, Guid? SellerStateId, string? SellerStateName, int PaymentTermsDays,
    string? InvoiceFooter, DateTime UpdatedUtc, string RowVersion);

public sealed record UpdateBillingSettingsRequest(
    decimal FuelSurchargePercent, decimal CodFeePercent, decimal CodMinimumFee, string TaxName, decimal TaxRatePercent, bool SplitIntraStateTax,
    string SellerName, string? SellerTaxId, string? SellerAddress, Guid? SellerStateId, int PaymentTermsDays, string? InvoiceFooter, string? RowVersion);

public sealed record RateCardDto(
    Guid Id, string ServiceType, string Zone, string ZoneLabel, decimal BaseWeightKg, decimal BasePrice, decimal AdditionalWeightStepKg,
    decimal AdditionalStepPrice, decimal MinimumCharge, bool IsActive, DateTime UpdatedUtc, string RowVersion);

public sealed record SaveRateCardRequest(
    string ServiceType, string Zone, decimal BaseWeightKg, decimal BasePrice, decimal AdditionalWeightStepKg, decimal AdditionalStepPrice,
    decimal MinimumCharge, bool IsActive, string? RowVersion = null);

/// <summary>Price a prospective booking. Weight and dimensions follow the shipment form: total actual weight, dimensions of one piece (all three or none).</summary>
public sealed record QuoteRequest(
    Guid OriginCityId, Guid DestinationCityId, string ServiceType, string PaymentMode, decimal CodAmount,
    decimal ActualWeightKg, decimal? LengthCm, decimal? WidthCm, decimal? HeightCm, int PackageCount, Guid? CustomerId = null);

public sealed record ChargeLinesDto(
    decimal Freight, decimal FuelSurchargePercent, decimal FuelSurcharge, decimal CodFee, decimal AdditionalCharges, decimal Discount,
    decimal TaxableAmount, string TaxName, decimal TaxRatePercent, decimal Cgst, decimal Sgst, decimal Igst, decimal Total);

/// <summary><c>Priced</c> is false when no active rate card covers the service and zone; <c>Message</c> then says so.</summary>
public sealed record QuoteDto(bool Priced, string Zone, string ZoneLabel, decimal ChargeableWeightKg, ChargeLinesDto? Charges, string? Message, string? PricingBasis = null);

// ---------------------------------------------------------------- Shipment charges

public sealed record ShipmentChargeDto(
    Guid ShipmentId, string TrackingNumber, bool Priced, string? Zone, string? ZoneLabel, string? ServiceType, decimal ChargeableWeightKg,
    ChargeLinesDto? Charges, string? AdditionalChargesNote, string? DiscountReason, DateTime? CalculatedUtc, DateTime? AdjustedUtc,
    Guid? InvoiceId, string? InvoiceNumber, bool CanAdjust, bool CanReprice, string? RowVersion, string? Message, string? PricingBasis = null);

public sealed record AdjustChargesRequest(decimal AdditionalCharges, string? AdditionalChargesNote, decimal Discount, string? DiscountReason, string? RowVersion);

// ---------------------------------------------------------------- Invoices

public sealed record InvoiceListItemDto(
    Guid Id, string Number, DateOnly IssueDate, DateOnly DueDate, string BillToName, string? BillToCompany, string BranchCode, int Shipments,
    decimal Total, decimal Balance, string Status, bool Overdue);

public sealed record InvoiceDetailsDto(
    Guid Id, string Number, Guid BranchId, string BranchCode, string BranchName, DateTime IssuedUtc, DateOnly IssueDate, DateOnly DueDate,
    string BillToParty, BillingPartyDto BillTo, bool IntraState, string TaxName, decimal TaxableAmount, decimal Cgst, decimal Sgst, decimal Igst,
    decimal Total, decimal AmountPaid, decimal AmountRefunded, decimal AmountAdjusted, decimal Balance, string Status, bool Overdue, string? Notes,
    string? VoidReason, DateTime? VoidedUtc, SellerDto Seller, List<InvoiceLineDto> Items, List<InvoicePaymentDto> Payments,
    bool CanRecordPayment, bool CanRefund, bool CanVoid, string RowVersion, CustomerSummaryDto? Customer = null);

public sealed record BillingPartyDto(string Name, string? Company, string? Address, string? Mobile, string? Email, string? TaxId, string? StateName);

public sealed record SellerDto(string Name, string? TaxId, string? Address, string? StateName, string? Footer);

public sealed record InvoiceLineDto(
    Guid ShipmentId, string TrackingNumber, string Description, decimal Freight, decimal FuelSurcharge, decimal CodFee, decimal AdditionalCharges,
    decimal Discount, decimal TaxableAmount, decimal TaxRatePercent, decimal Cgst, decimal Sgst, decimal Igst, decimal Total);

public sealed record InvoicePaymentDto(
    Guid Id, string Kind, string? Method, decimal Amount, string? Reference, DateOnly ReceivedOn, string? Notes, string RecordedBy, DateTime RecordedUtc);

/// <summary>A priced shipment that is not on an active invoice, with the customer it would be billed to by default.</summary>
public sealed record UninvoicedShipmentDto(
    Guid ShipmentId, string TrackingNumber, DateTime BookedUtc, string Status, string PaymentMode, string BillToParty, string CustomerName,
    string CustomerMobile, string? CustomerCompany, string? CustomerState, string OriginCity, string DestinationCity, decimal Total, string BranchCode,
    CustomerSummaryDto? Account = null);

public sealed record CreateInvoiceRequest(List<Guid> ShipmentIds, string? BillToParty, string? CustomerTaxId, string? Notes, DateOnly? IssueDate);

public sealed record RecordPaymentRequest(string Kind, string? Method, decimal Amount, string? Reference, DateOnly? ReceivedOn, string? Notes, Guid IdempotencyKey, string? RowVersion);

public sealed record VoidInvoiceRequest(string Reason, string? RowVersion);

// ---------------------------------------------------------------- Cash on delivery

public sealed record CodCollectionDto(
    Guid Id, Guid ShipmentId, string TrackingNumber, decimal Amount, DateTime CollectedUtc, string? CollectedBy, string? BranchCode, string Status,
    DateTime? DepositedUtc, string? DepositedBy, DateTime? RemittedUtc, string? RemittanceReference, string SenderName);

public sealed record CodSummaryDto(decimal WithAgents, int WithAgentsCount, decimal AtBranch, int AtBranchCount, decimal Remitted, int RemittedCount);

public sealed record CodListDto(CodSummaryDto Summary, PagedResult<CodCollectionDto> Page);

public sealed record CodDepositRequest(List<Guid> Ids);

public sealed record CodRemitRequest(List<Guid> Ids, string Reference);


// ---------------------------------------------------------------- Dashboard

/// <summary>Billing figures for the dashboard period (invoiced, collected) and now (outstanding, overdue, COD held).</summary>
public sealed record BillingKpisDto(decimal Invoiced, decimal Collected, decimal Outstanding, decimal Overdue, int OverdueInvoices, decimal CodHeld, decimal Unbilled);

/// <summary>One page of a server-side paged list.</summary>
public sealed record PagedResult<T>(int TotalCount, int Page, int PageSize, List<T> Items);
