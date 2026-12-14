# Phase 7 — Billing & Notifications (master specification §11, §12; Phase 7)

This phase prices every booking, issues GST tax invoices, records payments, refunds and adjustments, reconciles cash on delivery, and sends customer email and SMS updates through a transactional outbox. It also moves all Razor component code into `.razor.cs` code-behind files, and an architecture test now enforces that.

## 1. Requirement understanding

| Spec item | Delivered |
|---|---|
| Courier charge calculator, weight, volumetric, zone and service pricing | Rate cards per service (Economy, Standard, Express, Same day) × zone (Local = same city, Within state, National). Chargeable weight is the higher of actual and volumetric weight, using the same rules as booking. Base price up to a base weight, then a price per started step, with a minimum charge. |
| COD charges, fuel surcharge, discounts | Fuel surcharge % on freight. COD fee % of the COD amount with a minimum. Managers can add charges or a discount per shipment until it is invoiced. |
| Tax configuration, GST without hard-coded rates | Tax name and rate are settings. CGST + SGST when the billed party is in the seller's state (if splitting is on), otherwise IGST. Zero is a valid rate. Nothing is hard-coded. |
| Invoice generation | `INV-{year}-{000001}`, allocated in the database under a lock, so numbers are gap-free per year under concurrency. One customer, one branch and one state per invoice; up to 100 shipments. Seller details are copied onto the invoice when it is issued. A4 print view with the amount in words. |
| Payment recording, refunds and adjustments | Payments (any role with billing access), refunds and adjustments (managers and administrators only). Entries can't be edited or deleted. An idempotency key per request means a double-click or retry records only once. |
| Outstanding payment reports | Invoice list filters (unpaid, overdue, paid, void, dates, branch, search), CSV export, and dashboard figures for invoiced, collected, outstanding, overdue, COD held and not yet invoiced. |
| COD reconciliation | A collection is created when a delivery is confirmed with cash collected. The manager confirms hand-in at the branch, then the administrator records the payout to the sender with a reference. Bulk actions are all-or-nothing. |
| Notifications: email, SMS, templates, provider abstraction | `INotificationProvider` with SMTP (MailKit) and Twilio (REST over `IHttpClientFactory`). 36 templates (9 events × email/SMS × sender/receiver), 19 active by default, editable with live preview. |
| Retry, logs, failed queue, preferences, secure credentials | Retry after 1, 5, 15 and 60 minutes, then Failed after 5 attempts. Every attempt is logged. The outbox page shows failed messages and has a retry-all button. Opt-outs per address. Credentials are read from configuration or a secret store only, never returned by the API. |
| Background processing, failures don't roll back shipments | Messages are written in the **same transaction** as the tracking event (an EF Core `SaveChangesInterceptor`). A failure while queuing is logged and the shipment change still saves. Sending happens in a `BackgroundService`. |
| Triggers | Booked, picked up, dispatched, arrived at destination, out for delivery, delivered, delivery failed, delayed (a background check, at most once per shipment) and return initiated. |
| Optional WhatsApp | **Not built.** The provider interface allows it, but no WhatsApp provider exists. |

## 2. Architecture and design decisions

- **Billing belongs to the booking branch** (`Shipment.BranchId`). Managers and staff see and invoice only their branch; administrators see all. Branch isolation is enforced in the services, not only in the UI.
- **Charges are a separate row per shipment** (`ShipmentCharges`), recalculated when price inputs change (route, service, weight, dimensions, payment mode, COD amount) and **locked** while the shipment is on an active invoice. Voiding the invoice unlocks them. An invoiced shipment cannot be cancelled.
- **A booking with no matching rate card still saves**, unpriced. The shipment page shows "Not priced" with a Reprice button once a card exists. Bookings are never blocked by billing setup.
- **Invoice amounts are snapshots.** Lines copy the charge figures, and the invoice copies seller name, GSTIN, address, state and footer. Later changes to settings or the shipment do not change an issued invoice.
- **Money** is `decimal(18,2)` everywhere, rounded half away from zero per line. Rates use `decimal(9,4)`.
- **Outbox:** the interceptor maps each new tracking event to a notification event and queues one message per active template and reachable address, once per shipment and event. The dispatcher leases a batch with a single `UPDATE` (lock token and lease expiry), so several API instances never send the same message twice. Text is rendered at send time from the current template with public-safe values only: names, cities, status wording, expected date and tracking link. It never includes addresses, phone numbers or internal notes.
- **Delivery codes** (Phase 6 OTP) are now sent through the same providers by `NotificationOtpSender`. Codes are never stored in the outbox.
- **Razor code-behind:** every component's `@code`, `@functions` and `@inject` moved to a `partial class` in `X.razor.cs` (`[Inject]` properties). `RazorCodeBehindTests` fails the build's test run if any `.razor` file contains them, or if a `.razor.cs` file has no matching `.razor`.

## 3. Database

New tables, all with `RowVersion` concurrency, restricted deletes and UTC timestamps:

| Table | Purpose / key constraints |
|---|---|
| `BillingSettings` | Single row (`CK_BillingSettings_Singleton`): rates, seller details, terms, footer |
| `RateCards` | Unique (`ServiceType`, `Zone`) |
| `ShipmentCharges` | Unique `ShipmentId`; `InvoiceId` when locked |
| `DocumentSequences` | Invoice number allocation per prefix and year |
| `Invoices` | Unique `Number`; bill-to snapshot columns (`BillTo*`); status, totals, void reason |
| `InvoiceItems` | Filtered unique index `UX_InvoiceItems_ActiveShipment` on `ShipmentId WHERE IsActive = 1`, so a shipment can't be on two live invoices even under a race |
| `InvoicePayments` | Unique `IdempotencyKey` |
| `CodCollections` | Unique `ShipmentId`; status Collected → Deposited → Remitted |
| `NotificationTemplates` | Unique (`Event`, `Channel`, `Audience`) |
| `NotificationMessages` | Outbox: status, attempts, next attempt, lease; indexed for the dispatcher and per-shipment lists |
| `NotificationAttempts` | One row per send attempt |
| `NotificationOptOuts` | Unique (`Channel`, `Address`) |

`Shipments` gains `DelayNotifiedUtc`.

**Upgrade script `database/09-phase7-billing-notifications.sql`** (run once after script 08; safe to run again). It does the following:
- Creates the tables and indexes above.
- Adds `Shipments.DelayNotifiedUtc` and fills it for shipments already overdue, so upgrading does not send a burst of old delay messages.
- Inserts the settings row with **zero rates and no seller name**, so nothing is charged until an administrator sets them.
- Backfills cash collections from existing proofs of delivery with cash collected.
- Inserts the 36 default templates.

Existing shipments stay unpriced until repriced.

## 4. Files (new or substantially changed)

```
src/CourierTracking.Domain/Billing.cs, Notifications.cs            pricing, charges, invoices, payments, COD, templates, outbox entities
src/CourierTracking.Application/Features/Notifications/            provider abstractions and options
src/CourierTracking.Contracts/Api/BillingDtos.cs, NotificationDtos.cs, ICourierApi.cs
src/CourierTracking.Infrastructure/Persistence/BillingNotificationModel.cs
src/CourierTracking.Infrastructure/Billing/                         PricingService, InvoiceService, BillingQueries, CodService, BillingAdminService
src/CourierTracking.Infrastructure/Notifications/                   providers, outbox interceptor, dispatcher, delay notifier, admin service, default templates
src/CourierTracking.Infrastructure/BillingNotificationsRegistration.cs
src/CourierTracking.Api/Endpoints/BillingEndpoints.cs, NotificationEndpoints.cs
src/CourierTracking.Web/Components/Pages/Admin/Billing/             Invoices, NewInvoice, InvoiceDetails, InvoicePrint, CodCollections
src/CourierTracking.Web/Components/Pages/Admin/Settings/            BillingSettingsPage, NotificationSettings
src/CourierTracking.Web/Components/Pages/Admin/Notifications/       NotificationOutbox
src/CourierTracking.Web/Components/Pages/Admin/ManageShipment.Billing.cs   charges panel and customer messages
src/CourierTracking.Web/Services/DevelopmentBillingSeed.cs          Development-only demo prices and invoices
database/09-phase7-billing-notifications.sql
tests/.../Billing/BillingTests.cs, NotificationTests.cs, BillingNotificationsApiTests.cs, RazorCodeBehindTests.cs
```

Every `.razor` file in the Web project now has a `.razor.cs` partner holding its C#.

## 5. NuGet packages

- `MailKit` 5.1.0 (Infrastructure): SMTP. Microsoft's documentation recommends MailKit over `System.Net.Mail.SmtpClient` for new development.
- `Microsoft.Extensions.Http` 10.0.16 (Infrastructure): `IHttpClientFactory` for Twilio.

No other new packages. Both versions were checked on nuget.org.

## 6. Configuration (API)

```json
"Notifications": {
  "Enabled": true,
  "CompanyName": "CourierX",
  "TrackingUrlTemplate": "https://track.example.com/track/{trackingNumber}",
  "DefaultCountryCode": "+91",
  "DispatchIntervalSeconds": 10, "BatchSize": 25, "LeaseMinutes": 5,
  "DelayCheckIntervalMinutes": 30, "DelayLookbackDays": 7,
  "Email": { "Provider": "Smtp", "Host": "smtp.example.com", "Port": 587, "Security": "StartTls",
             "Username": "...", "Password": "<secret store>", "FromAddress": "no-reply@example.com", "FromName": "CourierX" },
  "Sms":   { "Provider": "Twilio", "AccountSid": "...", "AuthToken": "<secret store>", "From": "+1...", "MessagingServiceSid": null }
}
```

- `Provider` is `None` by default: messages on that channel are recorded as **Skipped**, and nothing is sent.
- `Log` writes messages to the API log and is refused outside Development. `appsettings.Development.json` uses it.
- Put `Password` and `AuthToken` in user secrets, environment variables (`Notifications__Email__Password`) or a vault, never in `appsettings.json`. The API validates provider settings at start-up and refuses to start with an incomplete SMTP or Twilio setup.
- `Delivery:OtpMode` may now be enabled outside Development once a real SMS or email provider is configured. With none, start-up still fails, as in Phase 6.

Rates, tax and seller details are **not** configuration: an administrator sets them in **Settings → Pricing & tax**.

## 7. API (under `/api/v1`, JWT)

| Method and route | Policy |
|---|---|
| `GET/PUT /billing/settings`, `POST /billing/rate-cards`, `PUT /billing/rate-cards/{id}` | Admin |
| `GET /billing/rate-cards` | Admin, BranchManager |
| `POST /billing/quote` | roles that can create shipments |
| `GET /shipments/{id}/charges` | Admin, BranchManager, Staff (own branch) |
| `PUT /shipments/{id}/charges`, `POST /shipments/{id}/charges/reprice` | Admin, BranchManager |
| `GET /invoices`, `GET /invoices/export` (CSV), `GET /invoices/uninvoiced`, `POST /invoices`, `GET /invoices/{id}`, `POST /invoices/{id}/payments` | Admin, BranchManager, Staff (own branch; refunds and adjustments need Admin or BranchManager) |
| `POST /invoices/{id}/void` | Admin, BranchManager |
| `GET /cod`, `POST /cod/deposit` | Admin, BranchManager |
| `POST /cod/remit` | Admin |
| `GET /dashboard/billing` | Admin, BranchManager |
| `/notifications/templates` (GET, PUT, preview), `/notifications/messages` (list, attempts, retry, retry-failed, cancel), `/notifications/opt-outs` (GET, POST, DELETE) | Admin |
| `GET /shipments/{id}/notifications` | Admin, BranchManager (recipients masked for managers) |

Errors use ProblemDetails:
- 400: validation.
- 403: role.
- 404: not found, or another branch's record.
- 409: business rule or concurrency conflict.

## 8. Blazor UI

Every page keeps markup in `.razor` and C# in `.razor.cs`.

- **Invoices** (`/admin/invoices`): status tabs, search, dates, branch (admin), paging, CSV export.
- **New invoice**: lists priced, uninvoiced shipments. After the first pick, only shipments for the same customer, state and branch can be selected (the server checks the same rule). Optional customer GSTIN, invoice date (up to 31 days back) and notes.
- **Invoice page**: totals, line items, CGST/SGST or IGST, bill-to and seller details, payment history. Record payment, refund or adjustment, offering only the types the role may record. Void with a reason.
- **Print** (`/admin/invoices/{id}/print`): an A4 tax invoice with SAC 996812 (courier services), place of supply, amount in words (Indian lakh/crore), and a VOID watermark.
- **Cash on delivery** (`/admin/cod`): totals with agents, at branch and remitted. Select and confirm hand-in; administrators record the payout with a reference.
- **Pricing & tax** (admin): seller details, tax, surcharges and rate cards, with a worked example.
- **Notification templates** (admin): provider status, template list by channel, editor with placeholders and live preview (SMS part count), opt-outs.
- **Notification outbox** (admin): status counts, filters, message text and attempt history, retry, cancel, retry all failed.
- **Booking form**: an estimated-charges panel on the last step that updates with payment mode and COD amount.
- **Shipment page**: a charges panel (reprice and adjust for managers, link to the invoice) and a customer-messages list.
- **Dashboard**: a Billing row of figures.
- **Sidebar**: a Billing group (Invoices; Cash on delivery for managers and admins) and three admin Settings entries.

## 9. Validation and error handling

- Domain methods validate amounts and states:
  - No negative charges, and a discount can't exceed charges.
  - A payment can't exceed the balance, and a refund can't exceed the net received.
  - Refunds, adjustments and discounts need a reason, and payments and refunds need a method.
  - An invoice with money still held can't be voided.
  - GSTIN format is checked when GST splitting is on.
- Concurrency conflicts return 409 with a "reload and try again" message. Duplicate-key races on invoice items, payments, rate cards and collections become 409 or are treated as already done (idempotent payments).
- Provider errors are stored, truncated, on the attempt and message. They are never shown to customers.
- The template renderer only substitutes the listed placeholders; unknown placeholders render empty, and the editor warns about them. Email is sent as plain text, so template or customer text cannot inject HTML.

## 10. Testing

```bash
dotnet test --project tests/CourierTracking.UnitTests
dotnet test --project tests/CourierTracking.ArchitectureTests
COURIER_TEST_SQL="Server=...;Database=CourierTrackingIntegrationTests;..." dotnet test --project tests/CourierTracking.IntegrationTests
```

New tests:
- **Unit:** 24 across `BillingTests` and `NotificationTests`. They cover zone resolution, weight steps and minimums, fuel, COD fee, CGST/SGST/IGST split and rounding, discount limits, invoice totals, the payment, refund, adjustment and void rules, COD transitions, template rendering and unknown placeholders, opt-out normalisation, and retry backoff.
- **Integration, against SQL Server:** 8.
  - Pricing on booking and quotes.
  - The invoice lifecycle with branch isolation and idempotent payments.
  - The one-customer-per-invoice rule.
  - COD deposit and remit permissions.
  - The outbox: queued in the same transaction, dispatched, recipient masking and the public-safe text.
  - Template editing and preview.
  - Admin-only billing configuration.
  - Retry backoff and the failed queue with a failing SMS provider.
- **Architecture:** `RazorCodeBehindTests` (2 tests).

## 11. Verification performed for this delivery

All on Linux with .NET SDK 10.0.116 and SQL Server 2022 in Docker.

- `dotnet build CourierTracking.slnx`: 0 errors, 0 warnings.
- Unit tests 205/205, architecture 7/7, integration 51/51 (none skipped).
- **Upgrade script 09:**
  - Restored a Phase 6 database backup and ran the script twice. The first run inserted 36 templates, 5 COD collections and 1 delay marker; the second inserted nothing.
  - Compared its schema with a newly created database: identical.
  - Also ran it on the local Development database before browser testing.
- **Browser (Playwright, Chromium):**
  - As admin, manager (Gurugram and Churu), staff and delivery agent: each page loads, or redirects to "Access restricted", as the role allows. No browser console errors.
  - Issued an invoice, recorded a ₹100 payment (status Partly paid, balance ₹915.54) and opened the print view.
  - Confirmed a COD hand-in.
  - Edited and previewed a template.
  - Booked a shipment as a manager: the form estimate (₹2,965.49) matched the saved price, and three booking messages were queued and sent by the development log provider within the dispatch interval.
  - Staff were offered payments only (no refund, adjustment or void). The Churu manager could not see a Gurugram invoice.
  - Dark mode, and a phone viewport (no sideways scrolling on the COD page).
  - Screenshots are in `phase7-screenshots/`.
- **Bugs found and fixed during this testing:**
  - The Development seed failed after script 09 because it tried to add COD collections the script had already backfilled.
  - The invoice line-items table was cut off.
  - The branch filter stretched across the page.
  - The template preview showed a status unrelated to the event.
  - Placeholder chips were oversized.
- A newly created database seeds without errors.

**Not verified:**
- A real SMTP server or Twilio account (only the development log provider and a failing test provider were exercised).
- Windows or IIS hosting, browsers other than Chromium, printing on paper, screen readers.

## 12. Security and performance

- Server-side role and branch checks on every billing endpoint. Other branches' invoices answer 404.
- Recipients are masked for non-admins. Customer messages carry only public-safe values.
- Provider credentials come only from configuration or a secret store and are never returned. The Log providers are refused outside Development.
- The outbox lease uses a single atomic `UPDATE`, so it is safe with several API instances. Each message is saved separately, so one bad message doesn't block a batch.
- List queries are projected, `AsNoTracking`, paged server-side, and use the new indexes. CSV export is capped at 10,000 rows.

## 13. Known gaps (deliberately not faked)

- **WhatsApp** is not implemented.
- **Customer module (§10):** customer profiles, customer-specific pricing and credit limits are not built. Invoices bill the sender or receiver recorded on the shipment, matched by name and mobile number.
- **No server-generated PDF.** Invoices print to PDF from the browser.
- **Place of supply is simplified:** the billed party's state (from the origin city for senders, the destination city for receivers) decides intra- or inter-state tax. Have this reviewed against your GST position before relying on it.
- **Existing shipments are unpriced** after upgrading until repriced from the shipment page. There is no bulk reprice.
- **Template edits** reach other API instances within 60 seconds (per-instance cache).
- **No credit notes as separate documents.** Refunds and adjustments are recorded on the invoice.
- **Reports module** (§13: revenue, tax, COD reports with PDF/Excel) is a later phase. Invoice CSV export and the dashboard figures are what exists now.
