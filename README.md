# CourierTracking — .NET 10 / Blazor / SQL Server

This repository implements phases 1–9 of the master specification's implementation plan, the reports module (§13, `PHASE_10_REPORTS.md`) and customer accounts (§10, `PHASE_11_CUSTOMERS.md`). The Super Admin and Customer roles and the customer self-service portal are still to do; see `PHASE_11_CUSTOMERS.md` §7.

## Implemented
- Cleanly separated Domain, Application, Infrastructure, Contracts, API and Blazor Web projects (dependency rules enforced by `tests/CourierTracking.ArchitectureTests`)
- SQL Server schema managed by **EF Core migrations** (`src/CourierTracking.Infrastructure/Persistence/Migrations`)
- ASP.NET Core Identity with four roles (Admin, BranchManager, Staff, DeliveryAgent), lockout after 5 wrong passwords, server-side role and branch checks
- Staff portal sign-in with a cookie (anti-forgery checked, rate-limited, 8 hours); API clients sign in with `POST /api/v1/auth/login` and get a 15-minute access token plus a rotating refresh token
- Operations portal with dashboard, shipment management, branches and staff (see `PHASE_5_ADMIN_PORTAL.md`)
- Delivery operations: pickup queue, manifests, delivery runs, attempts, delivery codes, proof of delivery, exceptions and returns (see `PHASE_6_DELIVERY_OPERATIONS.md`)
- Billing and notifications: rate cards, GST invoices, payments, COD reconciliation, email/SMS outbox (see `PHASE_7_BILLING_NOTIFICATIONS.md`)
- Public tracking website (`/`, `/track/{number}`) with a privacy-safe DTO, live SignalR updates and per-visitor rate limiting (see `PHASE_4_PUBLIC_TRACKING.md`)
- Unique tracking numbers from a locked annual counter; format configurable (`TrackingNumber:Prefix`, default `CRX2026000001`)
- Structured logging (Serilog, optional JSON), OpenTelemetry export, health checks (`/health/live`, `/health/ready`), ProblemDetails errors
- Reports: the 13 reports of §13 with filters, server-side pagination, totals, and CSV, Excel, PDF and print views; administrators see every branch, managers their own (see `PHASE_10_REPORTS.md`), plus an aged outstanding-payments report
- Customers: individual and business accounts with addresses, contract rates or a freight discount, credit limits checked at booking, payment terms on invoices, and an activity history (see `PHASE_11_CUSTOMERS.md`)
- Production hardening: security headers and CSP, Data Protection keys in SQL, optional or role-required two-step verification, audit log, per-account API limits, idempotent creates, container images, compose deployment, least-privilege SQL logins, CI workflow (see `PHASE_9_PRODUCTION_HARDENING.md`)

Phases 1–3 were re-verified against the master specification; see `PHASE_1_2_3_VERIFICATION.md` for what was checked, fixed and still missing.

## Requirements
- .NET SDK 10, SQL Server 2022 (or a compatible edition). The default connection string uses `localhost\SQLEXPRESS` with Windows authentication.
- Restore the EF Core command-line tool once: `dotnet tool restore` (version pinned in `dotnet-tools.json`).

## Run locally (Windows PowerShell)
```powershell
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet tool restore
dotnet run --project src/CourierTracking.Web --launch-profile https
```
In a second terminal (the Web app calls the API for all data, including public tracking):
```powershell
$env:ASPNETCORE_ENVIRONMENT='Development'
dotnet run --project src/CourierTracking.Api --launch-profile https
```
In Development the Web app creates or upgrades the database on start and adds demo branches, users and shipments (sign in as `admin@courier.local` / `Admin@12345!`). Demo accounts exist only in Development.

## Database setup and upgrades
Full steps: `docs/Deployment/README.md`. In short:
- **New database:** `dotnet ef database update --project src/CourierTracking.Infrastructure`, with `ConnectionStrings__CourierDb` set. Or give your DBA the script from `dotnet ef migrations script --idempotent --project src/CourierTracking.Infrastructure -o migrate.sql`, run with `sqlcmd -I` or SSMS.
- **Existing database from earlier releases** (built by `EnsureCreated` or the scripts in `database/`): back it up, run any upgrade scripts it has not had (04 to 09), then `database/10-adopt-ef-migrations.sql` once, then `dotnet ef database update`.
- Outside Development, the Web app **does not change the schema**: it refuses to start if migrations are pending and says what to run. Set `Database:ApplyMigrationsOnStartup=true` only if you deliberately want automatic upgrades.
- Every environment gets the roles, location masters, billing settings and message templates on start. The **first administrator** is created from `COURIER_ADMIN_EMAIL` and `COURIER_ADMIN_PASSWORD` if that account does not exist; an existing account is never changed, so remove the variables after the first sign-in.

## Security notes for production
- Set a unique `Jwt:SigningKey` (32+ bytes, same in both apps) from a secret store; the apps refuse the development key outside Development.
- Set `ReverseProxy:KnownProxies` in both apps so rate limits apply per visitor, not per proxy.
- Public tracking and sign-in rate limits are per app instance; several instances need a gateway limit or shared counters.
- Email/SMS credentials (`Notifications:Email:Password`, `Notifications:Sms:AuthToken`) and SQL credentials belong in a secret store or environment variables, never in `appsettings.json`.
- Proof-of-delivery files are on local disk outside web roots; several API servers need shared storage behind `IFileStorage`.
- Require two-step verification for administrators (`Security:RequireMfaForRoles`), encrypt the Data Protection keys with a certificate (`DataProtection:CertificatePath`), and run the apps with the restricted login from `database/11-least-privilege-logins.sql`.
- Customer accounts (Phase 11): profiles, addresses, customer pricing, credit limits, account invoicing. See `PHASE_11_CUSTOMERS.md`.
- Not implemented yet: Super Admin and Customer roles, a customer self-service portal, fine-grained permissions.
- Phases 4 to 11 and the 1–3 re-verification were built and tested with .NET SDK 10.0.116 and SQL Server 2022 on Linux; see each phase document for exactly what was verified.

## Project tree
`src/` contains Domain, Contracts, Application, Infrastructure, Api and Web. `tests/` contains UnitTests, IntegrationTests (need SQL Server via `COURIER_TEST_SQL`, otherwise skipped) and ArchitectureTests. Run `dotnet test --solution CourierTracking.slnx`.

## Phase 2 update — Shipment operations
See `PHASE_2_UPDATE.md`. The admin portal now includes `/admin/shipments` with SQL-backed search, status filtering, server-side pagination, and links to manage or publicly track each shipment.

## Phase 3: Branch and staff operations
See `PHASE_3_UPDATE.md` for the branch/hub and staff-management slice, route permissions, and existing-database upgrade instructions. For an existing database created by the earlier starter, back it up and run `database/phase-3-branch-staff-upgrade.sql`; see "Database setup and upgrades" above for the full order.

## Pickup, dispatch, delivery and POD — first version (file named `PHASE_4_UPDATE.md`)
Superseded by the master-specification Phase 6 below. See `PHASE_4_UPDATE.md` for history. For an existing Phase 3 database, run `database/phase-4-operations-upgrade.sql` before starting the Web app. The Development-only seed now creates demo branches, an Admin, Branch Manager, pickup staff, delivery agent and sample shipment workflow data. Do not use demo passwords outside a local Development environment.


## API-first Web integration

The Blazor Web project now consumes operational functions through the typed Refit client (`ICourierApi`). Run `CourierTracking.Api` and `CourierTracking.Web` together; see `API_REFIT_INTEGRATION.md` for ports, JWT configuration, endpoint coverage, and deployment notes.

## Phase 4 (master specification) — Public tracking
See `PHASE_4_PUBLIC_TRACKING.md`. Summary:

- **Existing databases: back up, stop both apps and run `database/06-tracking-sequence-identity-fix.sql` once.** Without it, the first shipment booked in each new calendar year fails. The script is idempotent.
- Customers track at `/track/{number}` (`/`, `/track?q=` and the old `/?id=` links redirect there). Input is normalised, so `crx-2026-000001` works.
- `GET /api/v1/tracking/{trackingNumber}` returns a public-safe DTO or ProblemDetails (`400/404/429/503`). The hub at `/hubs/tracking` pushes updates after every committed pickup, dispatch, delivery or status change.
- This phase also fixes the cause of the pickup/dispatch "concurrency" errors: new tracking events were being saved as UPDATEs.
- Homepage statistics, testimonials and coverage come from `PublicSite` configuration. They are empty in production settings until you supply real figures.

## Phase 5 (master specification) — Admin & staff portal
See `PHASE_5_ADMIN_PORTAL.md`. Summary:

- **Existing databases: back up, stop both apps and run `database/07-phase5-operations-portal.sql` once** (after script 06). It adds the booking, contact, package and payment columns, branch profile columns and three indexes. It is idempotent.
- **Everyone must sign in again after upgrading**: API tokens now carry the user's security stamp so that locking an account or resetting a password signs that user out everywhere.
- Portal routes: `/admin` (dashboard), `/admin/shipments`, `/admin/new`, `/admin/shipment/{id}` (and `/edit`, `/label`), `/admin/branches`, `/admin/staff`. Each role sees only its menu items and data.
- New API settings: `Operations` (time zone for "today" and the dashboard) and `ShipmentRules` (which statuses allow edit and cancel, volumetric divisor, chargeable-weight rounding).

## Phase 6 (master specification) — Delivery operations
See `PHASE_6_DELIVERY_OPERATIONS.md`. Summary:

- **Existing databases: back up, stop both apps and run `database/08-phase6-delivery-operations.sql` once** (after script 07). It adds custody, attempts, manifests, proof files, exceptions and returns. It is idempotent.
- New portal pages: `/admin/pickups`, `/admin/deliveries` (with printable run sheets), `/admin/manifests` (with scan-to-load/receive and printable manifests). The shipment page now offers only the next steps that the role, custody and status allow.
- New API settings: `Delivery` (attempt limit, signature/photo rules, delivery codes, upload limits) and `FileStorage:RootPath` (proof files; keep it outside any web root, back it up).
- Keep `Delivery:OtpMode` at `Disabled` in production unless a real SMS or email provider is configured (Phase 7). The API refuses to start otherwise outside Development.

## Phase 7 (master specification) — Billing and notifications
See `PHASE_7_BILLING_NOTIFICATIONS.md`. Summary:

- **Existing databases: back up, stop both apps and run `database/09-phase7-billing-notifications.sql` once** (after script 08). It adds pricing, invoices, payments, COD collections and the notification outbox, and is idempotent. Existing shipments stay unpriced until repriced.
- After upgrading, an administrator must fill in **Settings → Pricing & tax** (seller name, GSTIN and state, tax rate, surcharges) and add rate cards. Until then nothing is charged and invoices cannot be issued.
- New API settings: `Notifications` (company name, tracking link, providers). Providers default to `None` (messages are skipped). `Log` is Development-only.
- Every Razor component keeps its C# in a `.razor.cs` code-behind file; `RazorCodeBehindTests` enforces this.

## Phase 8 (master specification) — Premium UI
See `PHASE_8_PREMIUM_UI.md`. Summary:

- **Database: one new EF Core migration** (`AddUserThemePreference`, a nullable column on `AspNetUsers`). Development applies it on start; elsewhere run `dotnet ef database update --project src/CourierTracking.Infrastructure` (or the idempotent script) before starting the new version. No upgrade script in `database/` is needed.
- Dashboard: twelve-month bookings/deliveries, delivery success and SLA, and invoiced/collected charts, each with a table view.
- Top bar: an alerts bell scoped to the user's role and branch, and a Light / Dark / System theme menu saved on the account.
- Forms and filters: a searchable city picker (replaces the three country/state/city drop-downs) and a date-range picker with presets on shipments and invoices.
- Accessibility: axe-core reports no WCAG 2.1 A/AA or best-practice violations on 28 pages in light and dark, at desktop and phone widths.


## Phase 9 (master specification) — Production hardening
See `PHASE_9_PRODUCTION_HARDENING.md`. Summary:

- **Database: three new EF Core migrations** (audit log and Data Protection keys, idempotency records, performance indexes). Apply them with `dotnet ef database update --project src/CourierTracking.Infrastructure` before starting the new version; Development applies them on start. Everyone is signed out once.
- Security: CSP and other security headers on both apps, two-step verification (`/account/security`, optional or required per role), audit log (`/admin/audit`, CSV export), per-account API rate limit, `Idempotency-Key` on shipment, manifest and invoice creation.
- Operations: JSON logs (`Logging:Json`), OpenTelemetry (`OTEL_EXPORTER_OTLP_ENDPOINT`), proof-file storage health check; dashboard, list and queue queries tuned and measured at 200,000 shipments.
- Deployment: `Dockerfile` (api, web, migrator), `deploy/compose.yaml`, `database/11-least-privilege-logins.sql`, `.github/workflows/ci.yml`. See `docs/Deployment/README.md`.
