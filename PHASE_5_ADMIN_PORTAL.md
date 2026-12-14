# Phase 5 — Admin & Staff Portal (master specification §5, §6, §8, §16; Phase 5)

This phase replaces the earlier admin pages with a complete operations portal: dashboard, shipment
management (list, booking form, edit, view, cancel, duplicate, label and airway bill, CSV export), branch
management and staff management. All data goes through the API; the Web app holds no business rules of
its own beyond client-side validation that reuses the server's validator.

> Numbering: this follows the master specification's phases. The repository's older `PHASE_4_UPDATE.md`
> (pickup/dispatch/delivery) corresponds to master Phase 6; its features are kept and now live inside the
> new shipment page.

## 1. Requirement understanding

| Spec item | Delivered |
|---|---|
| §5 KPI cards | Shipments in scope, pending pickup, in transit, out for delivery, overdue, COD in pipeline, active branches ("right now"); bookings, delivered, failed attempts, returned, cancelled, delivery success %, average delivery time, SLA compliance (selected period) |
| §5 analytics | Daily bookings vs deliveries chart (with table view), current status mix, branch performance table, top destination cities, recent bookings, overdue alerts |
| §5 date filters | Today, Yesterday, Last 7 days, Last 30 days, Custom range (max 366 days), in the operations time zone |
| §6 booking form | All Basic, Sender, Receiver and Package fields; payment mode and COD amount. 5-step form with per-step validation, live volumetric/chargeable weight, review step |
| §6 operations | Add, edit (configurable statuses, optimistic concurrency), view, cancel (reason required, audit kept), duplicate, shipping label 4×6, airway bill A4, browser print/PDF, CSV export (filtered or selected rows), assign pickup/delivery staff, record pickup/dispatch/out-for-delivery/failed/retry/POD, full history |
| §6 rules | `ShipmentRules` configuration decides which statuses allow edit and cancel; tracking history is never edited or deleted |
| §8 branches | Code, name, type (Head office / Branch / Hub), address, city, state, postal code, contact number, manager (derived), operating hours, active flag. Add, edit, activate/deactivate (blocked while shipments are active), branch details with 30-day KPIs, inventory by status and team |
| §16 layout | Sidebar grouped by role, top bar with global search (exact tracking number opens the shipment), quick add, theme toggle, profile menu with sign out, breadcrumbs, mobile off-canvas navigation |
| §16 table | Search (debounced, matches tracking number, names, mobiles, cities, reference), sorting, filters (status, service, branch, booked date range, overdue only), pagination, column visibility, bulk selection, export |
| §16 components | KPI cards, status badges, confirmation dialogs, toasts, skeletons, empty and error states, stepper form, pager, breadcrumbs, keyboard support (Escape closes dialogs, focus management) |
| §16 dark mode | Full light and dark themes; choice stored in a cookie so it survives reloads and new tabs |
| Staff management | List and filter staff, create account, edit name/role/branch, lock/unlock, reset password (lock and reset sign the user out everywhere) |

## 2. Architecture and design decisions

* **Server-side authority.** Every endpoint is protected by a role policy (`ApiPolicies`) *and* a per-request
  `OperatorScope`: Branch Managers and Staff see only their branch; Delivery Agents see only shipments assigned
  to them. Forbidden shipments return 403/404 rather than leaking data; managers cannot widen the dashboard
  scope by passing another `branchId`.
* **Role matrix (API).**

  | Action | Admin | Branch Manager | Staff | Delivery Agent |
  |---|---|---|---|---|
  | List/view shipments | all | own branch | own branch | assigned to them |
  | Book / edit | ✓ | ✓ (books into own branch) | ✓ | — |
  | Cancel | ✓ | ✓ | — | — |
  | Assign staff / change branch | ✓ | ✓ | — | — |
  | Pickup | ✓ | ✓ | ✓ | — |
  | Dispatch | ✓ | ✓ | — | — |
  | Out for delivery, failed/retry, POD | ✓ | ✓ | — | ✓ |
  | Dashboard | all branches | own branch | — | — |
  | Branches | manage | view own | — | — |
  | Staff | manage (not other admins) | view own branch | — | — |

* **Shipment details as value objects.** `ShipmentDetails.cs` adds `ContactDetails`, `PackageDetails`,
  `PaymentDetails` (EF `ComplexProperty`, same table), plus `WeightRules` (volumetric = L×W×H×pieces ÷ divisor,
  chargeable = max(actual, volumetric) rounded up to the configured increment). All amounts and weights are
  `decimal`.
* **Configurable rules with safe limits.** `ShipmentRules:EditableStatuses` / `CancellableStatuses` are validated
  at startup against what the domain transition table allows (for example, a delivered shipment can never be made
  editable by configuration).
* **Optimistic concurrency.** Edit and cancel send the shipment's `rowVersion`; a stale version returns 409 and the
  form offers "Load the latest version". Cancellation reasons are internal and never appear on public tracking.
* **Token revocation.** API JWTs now carry the user's security stamp (`ct_sstamp`). Locking an account or resetting
  its password rotates the stamp, so existing tokens stop working within 30 seconds (the stamp is checked on every
  request and cached for 30 seconds per user).
* **Exception mapping.** `ApiExceptionHandler` now maps domain rule violations to 409, domain validation to 400 and
  not-found to 404 with their curated message. Anything else is still logged and answered without internals.
* **Charts without a JS library.** The trend chart, status mix and bar lists are HTML/CSS, which avoids adding a
  charting dependency and works with server rendering, print and dark mode. Colours were checked for colour-vision
  separation and contrast; the light-mode chart has a "Show as table" view.
* **Barcodes.** Code 128 (subset B) is generated in `Application/Common/Code128.cs` and rendered as SVG; no NuGet
  package. Output was verified by decoding with zbar.
* **CSV export.** UTF-8 with BOM (opens correctly in Excel), RFC 4180 quoting, and a formula-injection guard: any
  cell starting with `=`, `+`, `-`, `@`, tab or CR is prefixed with `'`. This is why mobile numbers starting with
  `+91` appear as `'+91…` in raw CSV. Export is capped at 10,000 rows and contains no street addresses.

## 3. Database

`database/07-phase5-operations-portal.sql` (new, idempotent):

* `Shipments`: shipment type, service type, transport mode, reference number, expected delivery date; sender and
  receiver company, mobile, email, address lines, postal code; package type, description, count, actual weight,
  L/W/H, volumetric and chargeable weight, declared value, fragile flag, special instructions; payment mode, COD
  amount; `UpdatedUtc`, `CancelledUtc`, `CancellationReason`, `CreatedByUserId`.
* `Branches`: type, postal code, contact number, operating hours, `UpdatedUtc`.
* Indexes: `IX_Shipments_BookedUtc`, `IX_Shipments_Status_ExpectedDeliveryDate`, `IX_Shipments_DeliveredUtc`.

Existing rows get safe defaults (Standard service, Parcel, Surface, 1 piece, Prepaid, 0 weight). The portal shows
weights of 0 as "Not recorded", and editing such a shipment requires the missing contact and package details.

**Upgrade an existing database:** back up, stop both apps, make sure `06-tracking-sequence-identity-fix.sql` has been
run, then run `07-phase5-operations-portal.sql` once. Running it again is harmless.

## 4. Files

**Domain:** `ShipmentDetails.cs` (new: value objects, enums, `WeightRules`, `ShipmentLifecycle`); `Shipment.cs`
(book with details, `UpdateDetails`, `Cancel` with reason).

**Application:** `Common/Code128.cs`, `Common/CsvBuilder.cs`, `Common/ConcurrencyConflictException.cs`,
`Features/Dashboard/DashboardPeriod.cs`, `Features/Operations/OperationsClock.cs`,
`Features/Organization/OrganizationValidation.cs`, `Features/Shipments/ShipmentFormValidation.cs`,
`Features/Shipments/ShipmentPolicy.cs`; tracking snapshot/projection extended with service, pieces and expected date.

**Contracts:** `Api/OperationsDtos.cs` (shipment, list, dashboard, branch, staff DTOs), `Api/ICourierApi.cs`
(Refit methods), `TrackingDtos.cs`.

**Infrastructure:** `Queries/ShipmentQueries.cs`, `Queries/DashboardQueries.cs`, `Queries/OrganizationQueries.cs`,
`Queries/OperatorScope.cs`; `AppDbContext.cs` mappings; `Services.cs` (writer: create/update/cancel/branch);
`Persistence/PublicTrackingReader.cs`.

**API:** `Endpoints/ShipmentEndpoints.cs`, `DashboardEndpoints.cs`, `BranchEndpoints.cs`, `StaffEndpoints.cs`,
`LocationEndpoints.cs`, `EndpointResults.cs`; `Authorization/ApiPolicies.cs`, `Authorization/TokenRevocation.cs`;
`Middleware/ApiExceptionHandler.cs`; `Program.cs`; `appsettings.json`.

**Web:**
* Layout: `Layout/MainLayout.razor` (portal shell rewritten; public layout unchanged), `Layout/PrintLayout.razor`.
* Pages (`Components/Pages/Admin/`): `Dashboard`, `Shipments`, `ShipmentForm`, `ManageShipment`, `ShipmentLabel`,
  `Branches`, `BranchDetails`, `Staff`; plus `Pages/AccessDenied.razor`.
* Components (`Components/Portal/`): `KpiCard`, `StatusBadge`, `PageHeader`, `ConfirmDialog`, `ToastHost`, `Notice`,
  `EmptyState`, `Skeleton`, `FieldMessage`, `Pager`, `TrendChart`, `BarList`, `ContactFields`, `Barcode`.
* Services: `ApiProblem`, `ToastService`, `PortalText`, `PortalClaims`, `ThemePreference`,
  `DevelopmentShipmentSeed`; `TrackingTimeFormatter` (`ToUtc`), `ApiTokenFactory` (security stamp claim).
* Assets: `wwwroot/css/portal.css` (design tokens, light/dark, responsive, print), `wwwroot/js/portal.js`
  (theme cookie, file download, print, focus).
* Modified: `App.razor` (theme attribute, assets), `Routes.razor` (access messages), `_Imports.razor`,
  `LocationMasters.razor` (header), `Tracking/TrackingSummary.razor` (service, pieces, expected delivery),
  `Program.cs` (display-name claim, access-denied path, toast service, development seed).
* **Removed** (replaced by the pages above): `Pages/Admin.razor`, `Shipments.razor`, `CreateShipment.razor`,
  `ManageShipment.razor`, `Branches.razor`, `Staff.razor`. Their routes still work: `/admin`, `/admin/shipments`,
  `/admin/new` (create), `/admin/shipment/{id}`, `/admin/branches`, `/admin/staff`.

**Tests:** `UnitTests/Shipments/*` (domain, rules, weights), `IntegrationTests/OperationsPortalApiTests.cs`;
`ApiFixture.cs` and `PublicTrackingApiTests.cs` updated for the new booking fields.

## 5. NuGet packages

Added: **FluentValidation 12.2.0** (Application). No other packages were added in this phase; versions from Phase 4
are unchanged (`10.0.16` for Microsoft packages).

## 6. Configuration

**API `Operations`** — `TimeZone` (`Asia/Kolkata`) and `TimeZoneLabel` (`IST`). Dashboard days, "today" and overdue
checks use this zone.

**API `ShipmentRules`** — `EditableStatuses` (default `["Booked"]`), `CancellableStatuses` (default
`["Booked","PickedUp"]`), `VolumetricDivisor` (5000, allowed 1000–10000), `ChargeableWeightIncrementKg` (0.5,
allowed 0–5). Invalid values stop the API at startup with a clear message.

**Web** — no new settings. The theme is stored in the `ct_theme` cookie (`light`/`dark`, one year, `SameSite=Lax`;
it holds no personal data).

## 7. API (all under `/api/v1`, JWT required)

| Method & path | Policy |
|---|---|
| `GET /shipments` — `search, status, service, branchId, from, to, delayed, sort, desc, page, pageSize` | any staff role (scoped) |
| `GET /shipments/export` — same filters, optional `ids` | any staff role (scoped) |
| `GET /shipments/{id}` — details plus permitted actions | any staff role (scoped) |
| `POST /shipments`, `PUT /shipments/{id}` | ShipmentCreate |
| `POST /shipments/{id}/cancel` — `{ reason, rowVersion }` | ShipmentCancel |
| `PUT /shipments/{id}/assignment`, `PUT /shipments/{id}/branch` | AssignmentManage |
| `POST /shipments/{id}/pickup` · `/dispatch` · `/out-for-delivery` · `/failed-delivery` · `/retry-delivery` | per action (see matrix) |
| `POST /shipments/{id}/pod` | PodRecord |
| `GET /dashboard` — `period=today|yesterday|7d|30d|custom, from, to, branchId` | DashboardView |
| `GET /branches`, `GET /branches/{id}` | AssignmentManage (scoped) |
| `POST /branches`, `PUT /branches/{id}`, `PATCH /branches/{id}/active` | OrgManage |
| `GET /staff`, `GET /staff/assignment-options` | StaffView / AssignmentManage |
| `POST /staff`, `PUT /staff/{id}`, `POST /staff/{id}/lock`, `POST /staff/{id}/reset-password` | OrgManage |

Errors are `application/problem+json`: 400 with field `errors` for validation, 403, 404, 409 for rule and
concurrency conflicts (with a readable `detail`), 503 when the database is unreachable.

## 8. Validation and error handling

* One FluentValidation rule set (`ShipmentFormValidator`) runs in the browser for instant per-step messages and
  again in the API. Checks include mobile and postal-code formats (international-friendly, so Indian PIN codes
  and +91 numbers both pass), email, sensible weight, dimension and money limits, dimensions all three or none,
  and a COD amount only (and always) for cash-on-delivery bookings. The API also rejects an expected delivery
  date in the past, in the operations time zone.
* The Web app turns API problems into field messages or a banner (`ApiProblem`); a 401 says the session ended, a 5xx
  shows a generic message.
* Blocked actions explain why, for example "Assign pickup staff below…" before pickup, or the active-shipment count
  when deactivating a branch or changing a busy staff member's role.

## 9. Testing

```bash
dotnet test --solution CourierTracking.slnx
```

Integration tests need `COURIER_TEST_SQL` (see Phase 4 §10); without it they are reported as skipped. New coverage:
booking details and weight calculation, validation responses, edit concurrency and edit-after-pickup, invalid
transitions, cancellation permissions and privacy, branch isolation for list/detail/cancel/booking, list
search/filter/sort, CSV content and formula escaping, branch create/update/deactivate rules, staff create/edit/lock/
reset with token revocation, tokens without a security stamp, and every dashboard KPI including branch scoping.

## 10. Verification performed for this delivery

Run in a Linux container with .NET SDK 10.0.116 and SQL Server 2022 (Developer, Docker):

* `dotnet build CourierTracking.slnx` — 0 errors, 0 warnings.
* Tests — **127 passed**: 102 unit, 20 integration (against SQL Server), 5 architecture.
* Upgrade script: restored the Phase 4 database backup, ran `07` twice (both succeeded), and compared columns,
  types, nullability and indexes with a database created fresh by this version — identical. Both apps then ran
  against the upgraded database: dashboard, list, legacy shipment detail, edit form, label and public tracking
  loaded without errors.
* Browser (Playwright/Chromium), against the Development seed, with no console errors:
  * Admin: dashboard periods and tooltip; list filters, URL sync, sorting, column toggle, export of selected rows;
    global search; booking with step validation and weight estimate; label barcode decoded as the tracking number;
    airway bill printed to PDF; edit; pickup blocked until staff assigned; pickup → dispatch → out for delivery →
    POD → delivered; cancel dialog; public page shows service and pieces with no names, mobiles or addresses.
  * Branches: duplicate code message, create, deactivation refused with active shipments; staff create, lock,
    busy-role-change message, Escape closes dialogs.
  * Branch Manager: dashboard scoped to own branch, read-only staff, access-restricted page for admin routes.
  * Staff: lands on shipments, sees only permitted menu items, access-restricted page for the dashboard.
  * Dark theme persists across reloads; iPhone 13: agent list, collapsible filters, off-canvas menu, shipment page.

Not verified here: Windows/IIS hosting, SQL Server Express with Windows authentication, browsers other than
Chromium, screen readers, real label printers.

## 11. Security and performance

* Branch and assignment scoping happens in the query (`OperatorScope`), not after loading, so counts, pages and
  exports never include rows the caller cannot see.
* List, dashboard and export queries are `AsNoTracking` projections with server-side paging; dashboard figures are
  SQL aggregates (counts, grouped buckets, `DATEDIFF` averages). The exception is SLA compliance, which loads three
  columns (branch, expected date, delivered time) for shipments delivered in the period, because "on time" is judged
  by the local date in the operations time zone. For very high volumes this is a candidate for a SQL `AT TIME ZONE`
  query. New indexes cover the newest-first list, overdue alerts and
  delivered-in-period queries.
* Staff passwords follow the Identity policy; the reset dialog can generate a strong password with a cryptographic
  random generator. Admin accounts and your own account cannot be locked, reset or edited from the staff page.
* **After upgrading, everyone must sign in again**: API tokens issued before this version have no security stamp
  and are rejected (401).

## 12. Known gaps (deliberately not faked)

* **Revenue, charges, invoices and COD collection** are Phase 7 (billing). The dashboard shows "COD in pipeline"
  (amounts still to collect on active shipments) but no revenue KPI or revenue chart, and the booking form has no
  charge breakdown, tax or payment status.
* **Excel (.xlsx) and server-side PDF** are not included (no library chosen yet). CSV opens in Excel; labels and
  airway bills print to PDF from the browser.
* **Bulk import, barcode/QR scanning, archiving, bulk status updates and inter-branch transfer/receive** are later
  phases. There is no **Super Admin** role yet; Admin is the top role.
* **Branch "Manager"** is shown from users holding the Branch Manager role at that branch, not a separate field.
* **Dimensions are per piece**; mixed-size consignments need one booking per size until multi-package support.
* The **overdue** KPI is a live snapshot, not a historical count for the selected period. Average delivery time
  and SLA compliance cover shipments delivered in the period.
* Theme preference is per browser (cookie), not stored on the user profile.
* Render mode is still Interactive Server for every page (inherited).
