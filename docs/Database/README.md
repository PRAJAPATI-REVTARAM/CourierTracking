# Database

SQL Server, EF Core 10 code first. The model is `src/CourierTracking.Infrastructure/AppDbContext.cs` (plus `Persistence/BillingNotificationModel.cs` and `Identity/ApiRefreshToken.cs`). Migrations are in `src/CourierTracking.Infrastructure/Persistence/Migrations`.

## Migrations

| Migration | Contents |
|---|---|
| `20261212123431_InitialCreate` | The full Phase 1–7 schema (identical to what upgrade scripts 04–09 produce) |
| `20261212124143_AddApiRefreshTokens` | `ApiRefreshTokens` table for API client sign-in |
| `20261212132327_AddUserThemePreference` | `AspNetUsers.ThemePreference` |
| `20261212172449_Phase9AuditAndDataProtection` | `AuditLogs`, `DataProtectionKeys` |
| `20261212174034_Phase9Idempotency` | `IdempotencyRecords` |
| `20261212175606_Phase9PerformanceIndexes` | Covering indexes on `Shipments.BookedUtc` and `DeliveredUtc`, filtered `IX_Shipments_Open` (shipments not delivered, cancelled or returned), filtered `ReferenceNumber` index, `TrackingEvents.OccurredUtc` |

Add a migration after changing the model:
```bash
dotnet ef migrations add <Name> --project src/CourierTracking.Infrastructure --output-dir Persistence/Migrations
```
`DesignTimeDbContextFactory` reads `ConnectionStrings__CourierDb`; only `migrations script` and `database update` need a reachable server.

## Tables

| Area | Tables |
|---|---|
| Identity | `AspNetUsers` (+ `DisplayName`, `BranchId`), `AspNetRoles`, `AspNetUserRoles`, `AspNetUserClaims`, `AspNetRoleClaims`, `AspNetUserLogins`, `AspNetUserTokens`, `ApiRefreshTokens` |
| Locations | `Countries`, `States`, `Cities` |
| Organisation | `Branches` (branches and hubs, `Type` column) |
| Shipments | `Shipments`, `TrackingEvents` (append-only history), `TrackingSequences` (annual counter), `ShipmentAssignments` |
| Operations | `PickupAttempts`, `DeliveryAttempts`, `DispatchManifests`, `DispatchManifestItems`, `ProofsOfDelivery`, `ProofOfDeliveryFiles` |
| Customers | `Customers` (unique `Code` CUS-nnnnnn, unique GSTIN when present, credit limit, payment terms, freight discount, status, home branch), `CustomerAddresses`, `CustomerRates` (contract rate per service and zone), `CustomerActivities` (account history); nullable `CustomerId` on `Shipments` and `Invoices`, `CustomerRateId` and `FreightDiscountPercent` on `ShipmentCharges` |
| Billing | `RateCards`, `BillingSettings`, `ShipmentCharges`, `Invoices`, `InvoiceItems`, `InvoicePayments`, `CodCollections`, `DocumentSequences` |
| Notifications | `NotificationTemplates`, `NotificationMessages` (outbox), `NotificationAttempts`, `NotificationOptOuts` |
| Security and operations | `AuditLogs` (append-only for the app login; who, what, when, IP, changed values without secrets), `DataProtectionKeys` (sign-in and antiforgery key ring for both apps), `IdempotencyRecords` (stored responses for `Idempotency-Key`, removed after 24 hours by a background job that also removes expired refresh tokens) |

## Conventions

- Keys are `uniqueidentifier` (Identity tables keep string ids).
- All `DateTime` columns hold UTC and are read back as `DateTimeKind.Utc`.
- Money is `decimal(18,2)`, percentages `decimal(6,3)`, weights `decimal(10,3)`, dimensions `decimal(8,2)`. No application column is floating point.
- Foreign keys restrict deletes. The exceptions cascade: Identity's own child tables, refresh tokens (removed with their user) and manifest items (a shipment taken off a draft manifest is deleted from it; manifests themselves are cancelled, never deleted). Tracking history is never deleted.
- `Shipments.TrackingNumber` has a unique index; tracking lookups use it.
- `Shipments.RowVersion` is a `rowversion` concurrency token: a stale edit gets HTTP 409.

## Differences from the table list in master specification §14

| Spec table | Here |
|---|---|
| Users, Roles, UserRoles | ASP.NET Core Identity tables |
| UserBranches | One branch per user (`AspNetUsers.BranchId`); multi-branch users are not supported yet |
| Permissions, RolePermissions | Not present: authorization is by role (`ApiPolicies`) |
| ShipmentStatuses, ShipmentStatusTransitions | Statuses and allowed transitions are in code (`ShipmentStatus`, `ShipmentLifecycle`), not configurable tables |
| Hubs | `Branches` with `Type = Hub` |
| ShipmentPackages | Package details are columns on `Shipments` (one package line per shipment, with a count) |
| ShipmentDocuments | Proof-of-delivery files only (`ProofOfDeliveryFiles`); no general document store |
| Customers, CustomerAddresses | `Customers`, `CustomerAddresses` (Phase 11). Sender, receiver and bill-to details are still copied onto each shipment and invoice, so history never changes when a profile is edited |
| PricingRules | `RateCards` |
| Payments | `InvoicePayments` |
| NotificationLogs, NotificationOutbox | `NotificationMessages` + `NotificationAttempts` |
| AuditLogs | `AuditLogs` |
| SystemSettings | Not present (`BillingSettings` holds billing configuration; the rest is app configuration) |
