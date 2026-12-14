using Refit;

namespace CourierTracking.Contracts.Api;

/// <summary>Authenticated operations API used by the Blazor staff portal. Non-success responses throw <see cref="ApiException"/>.</summary>
[Headers("Authorization: Bearer")]
public interface ICourierApi
{
    // Shipments
    [Get("/api/v1/shipments")] Task<PagedShipmentsDto> GetShipmentsAsync([Query] ShipmentListQuery query, CancellationToken ct = default);
    /// <summary>CSV export with the same filters as the list; <paramref name="ids"/> restricts it to selected rows. The caller disposes the response.</summary>
    [Get("/api/v1/shipments/export")] Task<HttpResponseMessage> ExportShipmentsAsync([Query] ShipmentListQuery query, [Query(CollectionFormat.Multi)] Guid[]? ids = null, CancellationToken ct = default);
    [Get("/api/v1/shipments/{id}")] Task<ShipmentDetailsDto> GetShipmentAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/shipments")] Task<ShipmentListItemDto> CreateShipmentAsync([Body] ShipmentFormRequest request, [Header("Idempotency-Key")] string? idempotencyKey = null, CancellationToken ct = default);
    [Put("/api/v1/shipments/{id}")] Task UpdateShipmentAsync(Guid id, [Body] ShipmentFormRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/cancel")] Task CancelShipmentAsync(Guid id, [Body] CancelShipmentRequest request, CancellationToken ct = default);
    [Put("/api/v1/shipments/{id}/assignment")] Task AssignShipmentAsync(Guid id, [Body] AssignShipmentRequest request, CancellationToken ct = default);
    [Put("/api/v1/shipments/{id}/branch")] Task UpdateShipmentBranchAsync(Guid id, [Body] UpdateShipmentBranchRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/pickup")] Task RecordPickupAsync(Guid id, [Body] ShipmentTransitionRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/dispatch")] Task RecordDispatchAsync(Guid id, [Body] ShipmentTransitionRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/out-for-delivery")] Task MarkOutForDeliveryAsync(Guid id, [Body] ShipmentTransitionRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/failed-delivery")] Task RecordFailedDeliveryAsync(Guid id, [Body] DeliveryFailureRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/retry-delivery")] Task RetryDeliveryAsync(Guid id, [Body] ShipmentTransitionRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/pod")] Task RecordPodAsync(Guid id, [Body] PodRequest request, CancellationToken ct = default);

    // Phase 6 — pickup, hub, exception and return operations
    [Post("/api/v1/shipments/{id}/pickup-failed")] Task RecordPickupFailureAsync(Guid id, [Body] PickupFailureRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/receive")] Task ReceiveAtOriginAsync(Guid id, [Body] ShipmentTransitionRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/hold")] Task PlaceOnHoldAsync(Guid id, [Body] HoldRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/resume")] Task ResumeAsync(Guid id, [Body] ResumeRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/return")] Task InitiateReturnAsync(Guid id, [Body] ReturnRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/return-complete")] Task CompleteReturnAsync(Guid id, [Body] CompleteReturnRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/otp/resend")] Task ResendOtpAsync(Guid id, CancellationToken ct = default);

    // Proof-of-delivery files (private; the Web host proxies reads for signed-in users)
    [Multipart]
    [Post("/api/v1/shipments/{id}/pod-files")] Task<PodFileDto> UploadPodFileAsync(Guid id, [AliasAs("kind")] string kind, [AliasAs("file")] StreamPart file, CancellationToken ct = default);
    [Delete("/api/v1/shipments/{id}/pod-files/{fileId}")] Task DeletePodFileAsync(Guid id, Guid fileId, CancellationToken ct = default);
    /// <summary>The caller disposes the response.</summary>
    [Get("/api/v1/shipments/{id}/pod-files/{fileId}")] Task<HttpResponseMessage> GetPodFileAsync(Guid id, Guid fileId, CancellationToken ct = default);

    // Operations queues, delivery runs and run sheets
    [Get("/api/v1/operations/queue")] Task<OperationsQueueDto> GetQueueAsync([Query] string queue, [Query] string? search = null, [Query] Guid? branchId = null, CancellationToken ct = default);
    [Post("/api/v1/operations/pickups/schedule")] Task<BulkResultDto> SchedulePickupsAsync([Body] SchedulePickupsRequest request, CancellationToken ct = default);
    [Post("/api/v1/operations/deliveries/start-run")] Task<StartRunResultDto> StartRunAsync([Body] StartRunRequest request, CancellationToken ct = default);
    [Get("/api/v1/operations/run-sheet")] Task<RunSheetDto> GetRunSheetAsync([Query] string agentId, [Query] string? date = null, CancellationToken ct = default);

    // Dispatch manifests
    [Get("/api/v1/manifests")] Task<List<ManifestSummaryDto>> GetManifestsAsync([Query] string? direction = null, [Query] string? status = null, CancellationToken ct = default);
    [Get("/api/v1/manifests/destinations")] Task<List<BranchDirectoryDto>> GetManifestDestinationsAsync(CancellationToken ct = default);
    [Post("/api/v1/manifests")] Task<ManifestSummaryDto> CreateManifestAsync([Body] CreateManifestRequest request, [Header("Idempotency-Key")] string? idempotencyKey = null, CancellationToken ct = default);
    [Get("/api/v1/manifests/{id}")] Task<ManifestDetailsDto> GetManifestAsync(Guid id, CancellationToken ct = default);
    [Get("/api/v1/manifests/{id}/candidates")] Task<List<ManifestCandidateDto>> GetManifestCandidatesAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/manifests/{id}/items")] Task<ManifestScanResultDto> LoadManifestItemAsync(Guid id, [Body] ManifestScanRequest request, CancellationToken ct = default);
    [Delete("/api/v1/manifests/{id}/items/{shipmentId}")] Task UnloadManifestItemAsync(Guid id, Guid shipmentId, CancellationToken ct = default);
    [Post("/api/v1/manifests/{id}/dispatch")] Task DispatchManifestAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/manifests/{id}/receive")] Task<ManifestScanResultDto> ReceiveManifestItemAsync(Guid id, [Body] ManifestScanRequest request, CancellationToken ct = default);
    [Post("/api/v1/manifests/{id}/close")] Task CloseManifestAsync(Guid id, [Body] CloseManifestRequest request, CancellationToken ct = default);
    [Post("/api/v1/manifests/{id}/cancel")] Task CancelManifestAsync(Guid id, CancellationToken ct = default);

    // Dashboard
    [Get("/api/v1/dashboard/trends")] Task<MonthlyTrendsDto> GetDashboardTrendsAsync([Query] int months = 12, [Query] Guid? branchId = null, CancellationToken ct = default);
    [Get("/api/v1/me/alerts")] Task<AlertsDto> GetMyAlertsAsync(CancellationToken ct = default);
    [Get("/api/v1/me/preferences")] Task<UserPreferencesDto> GetMyPreferencesAsync(CancellationToken ct = default);
    [Put("/api/v1/me/preferences")] Task SaveMyPreferencesAsync([Body] UpdatePreferencesRequest request, CancellationToken ct = default);
    // Phase 9: two-step verification for the signed-in account.
    [Get("/api/v1/me/mfa")] Task<MfaStatusDto> GetMyMfaAsync(CancellationToken ct = default);
    [Post("/api/v1/me/mfa/setup")] Task<MfaSetupDto> BeginMfaSetupAsync(CancellationToken ct = default);
    [Post("/api/v1/me/mfa/enable")] Task<MfaRecoveryCodesDto> EnableMfaAsync([Body] MfaCodeRequest request, CancellationToken ct = default);
    [Post("/api/v1/me/mfa/disable")] Task DisableMfaAsync([Body] MfaCodeRequest request, CancellationToken ct = default);
    [Post("/api/v1/me/mfa/recovery-codes")] Task<MfaRecoveryCodesDto> RegenerateRecoveryCodesAsync([Body] MfaCodeRequest request, CancellationToken ct = default);
    [Get("/api/v1/dashboard")] Task<DashboardDto> GetDashboardAsync([Query] string? period = null, [Query] string? from = null, [Query] string? to = null, [Query] Guid? branchId = null, CancellationToken ct = default);

    // Branches
    [Get("/api/v1/branches")] Task<List<BranchDto>> GetBranchesAsync(CancellationToken ct = default);
    [Get("/api/v1/branches/{id}")] Task<BranchDetailsDto> GetBranchAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/branches")] Task<BranchDto> CreateBranchAsync([Body] CreateBranchRequest request, CancellationToken ct = default);
    [Put("/api/v1/branches/{id}")] Task UpdateBranchAsync(Guid id, [Body] UpdateBranchRequest request, CancellationToken ct = default);
    [Patch("/api/v1/branches/{id}/active")] Task SetBranchActiveAsync(Guid id, [Query] bool active, CancellationToken ct = default);

    // Locations
    [Get("/api/v1/locations/countries")] Task<List<CountryDto>> GetCountriesAsync(CancellationToken ct = default);
    [Get("/api/v1/locations/states")] Task<List<StateDto>> GetStatesAsync([Query] Guid countryId, CancellationToken ct = default);
    [Get("/api/v1/locations/cities")] Task<List<CityDto>> GetCitiesAsync([Query] Guid? stateId = null, [Query] bool includeInactive = false, CancellationToken ct = default);
    [Post("/api/v1/locations/cities")] Task<Guid> CreateCityAsync([Body] CreateCityRequest request, CancellationToken ct = default);
    [Patch("/api/v1/locations/cities/{id}/active")] Task SetCityActiveAsync(Guid id, [Query] bool active, CancellationToken ct = default);

    // Staff
    [Get("/api/v1/staff")] Task<List<StaffDto>> GetStaffAsync([Query] string? search = null, [Query] string? role = null, [Query] Guid? branchId = null, CancellationToken ct = default);
    [Get("/api/v1/staff/assignment-options")] Task<List<StaffDto>> GetAssignmentOptionsAsync([Query] Guid branchId, CancellationToken ct = default);
    [Post("/api/v1/staff")] Task<object> CreateStaffAsync([Body] CreateStaffRequest request, CancellationToken ct = default);
    [Put("/api/v1/staff/{id}")] Task UpdateStaffAsync(string id, [Body] UpdateStaffRequest request, CancellationToken ct = default);
    [Post("/api/v1/staff/{id}/lock")] Task SetStaffLockAsync(string id, [Body] SetStaffLockRequest request, CancellationToken ct = default);
    [Post("/api/v1/staff/{id}/mfa/reset")] Task ResetStaffMfaAsync(string id, CancellationToken ct = default);
    [Post("/api/v1/staff/{id}/reset-password")] Task ResetStaffPasswordAsync(string id, [Body] ResetStaffPasswordRequest request, CancellationToken ct = default);

    // Phase 7 — billing
    [Get("/api/v1/billing/settings")] Task<BillingSettingsDto> GetBillingSettingsAsync(CancellationToken ct = default);
    [Put("/api/v1/billing/settings")] Task<BillingSettingsDto> UpdateBillingSettingsAsync([Body] UpdateBillingSettingsRequest request, CancellationToken ct = default);
    [Get("/api/v1/billing/rate-cards")] Task<List<RateCardDto>> GetRateCardsAsync(CancellationToken ct = default);
    [Post("/api/v1/billing/rate-cards")] Task<RateCardDto> CreateRateCardAsync([Body] SaveRateCardRequest request, CancellationToken ct = default);
    [Put("/api/v1/billing/rate-cards/{id}")] Task<RateCardDto> UpdateRateCardAsync(Guid id, [Body] SaveRateCardRequest request, CancellationToken ct = default);
    [Post("/api/v1/billing/quote")] Task<QuoteDto> QuoteAsync([Body] QuoteRequest request, CancellationToken ct = default);
    [Get("/api/v1/shipments/{id}/charges")] Task<ShipmentChargeDto> GetShipmentChargesAsync(Guid id, CancellationToken ct = default);
    [Put("/api/v1/shipments/{id}/charges")] Task<ShipmentChargeDto> AdjustShipmentChargesAsync(Guid id, [Body] AdjustChargesRequest request, CancellationToken ct = default);
    [Post("/api/v1/shipments/{id}/charges/reprice")] Task<ShipmentChargeDto> RepriceShipmentAsync(Guid id, CancellationToken ct = default);
    [Get("/api/v1/invoices")] Task<PagedResult<InvoiceListItemDto>> GetInvoicesAsync([Query] string? status = null, [Query] string? q = null, [Query] string? from = null, [Query] string? to = null, [Query] Guid? branchId = null, [Query] int page = 1, [Query] int pageSize = 25, [Query] Guid? customerId = null, CancellationToken ct = default);
    /// <summary>The caller disposes the response.</summary>
    [Get("/api/v1/invoices/export")] Task<HttpResponseMessage> ExportInvoicesAsync([Query] string? status = null, [Query] string? q = null, [Query] string? from = null, [Query] string? to = null, [Query] Guid? branchId = null, CancellationToken ct = default);
    [Get("/api/v1/invoices/uninvoiced")] Task<List<UninvoicedShipmentDto>> GetUninvoicedAsync([Query] string? q = null, [Query] Guid? branchId = null, [Query] Guid? customerId = null, CancellationToken ct = default);
    [Post("/api/v1/invoices")] Task<InvoiceDetailsDto> CreateInvoiceAsync([Body] CreateInvoiceRequest request, [Header("Idempotency-Key")] string? idempotencyKey = null, CancellationToken ct = default);
    [Get("/api/v1/invoices/{id}")] Task<InvoiceDetailsDto> GetInvoiceAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/invoices/{id}/payments")] Task<InvoiceDetailsDto> RecordInvoicePaymentAsync(Guid id, [Body] RecordPaymentRequest request, CancellationToken ct = default);
    [Post("/api/v1/invoices/{id}/void")] Task<InvoiceDetailsDto> VoidInvoiceAsync(Guid id, [Body] VoidInvoiceRequest request, CancellationToken ct = default);
    [Get("/api/v1/cod")] Task<CodListDto> GetCodCollectionsAsync([Query] string? status = null, [Query] string? q = null, [Query] Guid? branchId = null, [Query] int page = 1, [Query] int pageSize = 50, CancellationToken ct = default);
    [Post("/api/v1/cod/deposit")] Task<BulkResultDto> DepositCodAsync([Body] CodDepositRequest request, CancellationToken ct = default);
    [Post("/api/v1/cod/remit")] Task<BulkResultDto> RemitCodAsync([Body] CodRemitRequest request, CancellationToken ct = default);
    [Get("/api/v1/dashboard/billing")] Task<BillingKpisDto> GetBillingKpisAsync([Query] string? period = null, [Query] string? from = null, [Query] string? to = null, [Query] Guid? branchId = null, CancellationToken ct = default);

    // Phase 7 — notifications
    [Get("/api/v1/notifications/templates")] Task<NotificationTemplatesDto> GetNotificationTemplatesAsync(CancellationToken ct = default);
    [Put("/api/v1/notifications/templates/{id}")] Task SaveNotificationTemplateAsync(Guid id, [Body] SaveNotificationTemplateRequest request, CancellationToken ct = default);
    [Post("/api/v1/notifications/templates/preview")] Task<PreviewTemplateDto> PreviewNotificationTemplateAsync([Body] PreviewTemplateRequest request, CancellationToken ct = default);
    [Get("/api/v1/notifications/messages")] Task<NotificationMessagesDto> GetNotificationMessagesAsync([Query] string? status = null, [Query] string? channel = null, [Query] string? q = null, [Query] int page = 1, [Query] int pageSize = 25, CancellationToken ct = default);
    [Get("/api/v1/notifications/messages/{id}/attempts")] Task<List<NotificationAttemptDto>> GetNotificationAttemptsAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/notifications/messages/{id}/retry")] Task RetryNotificationAsync(Guid id, CancellationToken ct = default);
    [Post("/api/v1/notifications/messages/retry-failed")] Task<BulkResultDto> RetryFailedNotificationsAsync(CancellationToken ct = default);
    [Post("/api/v1/notifications/messages/{id}/cancel")] Task CancelNotificationAsync(Guid id, CancellationToken ct = default);
    [Get("/api/v1/notifications/opt-outs")] Task<List<NotificationOptOutDto>> GetOptOutsAsync([Query] string? q = null, CancellationToken ct = default);
    [Post("/api/v1/notifications/opt-outs")] Task AddOptOutAsync([Body] CreateOptOutRequest request, CancellationToken ct = default);
    [Delete("/api/v1/notifications/opt-outs/{id}")] Task RemoveOptOutAsync(Guid id, CancellationToken ct = default);
    [Get("/api/v1/shipments/{id}/notifications")] Task<List<NotificationMessageDto>> GetShipmentNotificationsAsync(Guid id, CancellationToken ct = default);
    // Phase 9: central audit log (administrators).
    [Get("/api/v1/audit-logs")] Task<PagedResult<AuditLogDto>> GetAuditLogsAsync([Query] string? from = null, [Query] string? to = null, [Query] string? category = null,
        [Query] string? action = null, [Query] string? entityType = null, [Query] string? entityId = null, [Query] string? userId = null, [Query] string? q = null,
        [Query] int page = 1, [Query] int pageSize = 50, CancellationToken ct = default);
    [Get("/api/v1/audit-logs/filters")] Task<AuditFiltersDto> GetAuditFiltersAsync(CancellationToken ct = default);
    [Get("/api/v1/audit-logs/export")] Task<HttpResponseMessage> ExportAuditLogsAsync([Query] string? from = null, [Query] string? to = null, [Query] string? category = null,
        [Query] string? action = null, [Query] string? entityType = null, [Query] string? entityId = null, [Query] string? userId = null, [Query] string? q = null, CancellationToken ct = default);

    [Get("/api/v1/reports")] Task<List<ReportDefinitionDto>> GetReportsAsync(CancellationToken ct = default);
    [Get("/api/v1/reports/{kind}")] Task<ReportResultDto> GetReportAsync(string kind, [Query] ReportQuery query, CancellationToken ct = default);
    [Get("/api/v1/reports/{kind}/export")] Task<HttpResponseMessage> ExportReportAsync(string kind, [Query] ReportQuery query, [Query] string format, CancellationToken ct = default);

    // Phase 11: customer accounts
    [Get("/api/v1/customers")] Task<PagedResult<CustomerListItemDto>> GetCustomersAsync([Query] string? q = null, [Query] string? type = null, [Query] string? status = null, [Query] Guid? branchId = null, [Query] int page = 1, [Query] int pageSize = 25, CancellationToken ct = default);
    [Get("/api/v1/customers/lookup")] Task<List<CustomerLookupDto>> LookupCustomersAsync([Query] string? q = null, [Query] int take = 10, CancellationToken ct = default);
    [Post("/api/v1/customers")] Task<CustomerDetailsDto> CreateCustomerAsync([Body] CustomerFormRequest request, [Header("Idempotency-Key")] string? idempotencyKey = null, CancellationToken ct = default);
    [Get("/api/v1/customers/{id}")] Task<CustomerDetailsDto> GetCustomerAsync(Guid id, CancellationToken ct = default);
    [Put("/api/v1/customers/{id}")] Task<CustomerDetailsDto> UpdateCustomerAsync(Guid id, [Body] CustomerFormRequest request, CancellationToken ct = default);
    [Put("/api/v1/customers/{id}/terms")] Task<CustomerDetailsDto> SetCustomerTermsAsync(Guid id, [Body] CustomerTermsRequest request, CancellationToken ct = default);
    [Put("/api/v1/customers/{id}/status")] Task<CustomerDetailsDto> SetCustomerStatusAsync(Guid id, [Body] CustomerStatusRequest request, CancellationToken ct = default);
    [Post("/api/v1/customers/{id}/addresses")] Task<CustomerDetailsDto> AddCustomerAddressAsync(Guid id, [Body] CustomerAddressRequest request, CancellationToken ct = default);
    [Put("/api/v1/customers/{id}/addresses/{addressId}")] Task<CustomerDetailsDto> UpdateCustomerAddressAsync(Guid id, Guid addressId, [Body] CustomerAddressRequest request, CancellationToken ct = default);
    [Delete("/api/v1/customers/{id}/addresses/{addressId}")] Task<CustomerDetailsDto> RemoveCustomerAddressAsync(Guid id, Guid addressId, CancellationToken ct = default);
    [Put("/api/v1/customers/{id}/rates")] Task<CustomerDetailsDto> SetCustomerRateAsync(Guid id, [Body] CustomerRateRequest request, CancellationToken ct = default);
    [Get("/api/v1/customers/{id}/activity")] Task<List<CustomerActivityDto>> GetCustomerActivityAsync(Guid id, [Query] int take = 50, CancellationToken ct = default);
    [Post("/api/v1/customers/{id}/notes")] Task AddCustomerNoteAsync(Guid id, [Body] CustomerNoteRequest request, CancellationToken ct = default);
}
