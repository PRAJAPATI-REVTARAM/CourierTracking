# Phase 9 — Production hardening

Master specification Phase 9 covers security, logging, performance, automated tests and deployment configuration. This document lists what was built, what was verified (and how), what you must do to upgrade, and what is still open.

Built and tested with .NET SDK 10.0.116 and SQL Server 2022 (Developer edition in Docker) on Linux.

## 1. What changed

### Security
| Area | What it does |
|---|---|
| Browser security headers (Web) | `Content-Security-Policy` with `script-src 'self'` (no inline script, no `eval`), `frame-ancestors 'none'`, `object-src 'none'`; `X-Content-Type-Options`, `X-Frame-Options: DENY`, `Referrer-Policy`, `Permissions-Policy` (camera allowed for delivery photos only), `Cross-Origin-Opener-Policy`. Signed-in pages and `/login` are `no-store`. Override the policy with `Security:ContentSecurityPolicy` |
| API security headers | A deny-all CSP (the API never serves pages), `nosniff`, `DENY`, `no-referrer`; authenticated responses are `no-store`. HSTS outside Development |
| Data Protection keys in SQL | Both apps keep their key ring in the `DataProtectionKeys` table (each under its own application name). Replacing a container or adding an instance no longer signs everyone out or breaks open forms. Optional at-rest encryption with a certificate (`DataProtection:CertificatePath` / `CertificatePassword`); startup stops if a configured certificate cannot be loaded |
| Two-step verification (TOTP) | Staff turn it on under **Account security** (`/account/security`) with any authenticator app; 10 one-time recovery codes; sign-in asks for the code on `/login/mfa`. A wrong code counts as a failed sign-in, so 5 wrong codes lock the account. Turning it on/off or an administrator reset (Staff page) ends the account's other sessions. `Security:RequireMfaForRoles` (e.g. `["Admin"]`) makes it mandatory: such accounts can only reach Account security until they set it up. API clients send the code in `Code` on `POST /api/v1/auth/login` |
| Audit log | `AuditLogs` table written by a SaveChanges interceptor in the same transaction as the change: staff accounts and roles, branches, locations, rate cards, billing settings, invoices, payments, COD collections, notification templates, manual charge adjustments, shipment bookings, edits and cancellations. Security events too: sign-in, failed sign-in, lockout, sign-out, two-step changes, recovery-code use, API token issue/refresh/revoke, access denied, exports. Secrets (password hashes, keys, stamps) are never recorded. Admin page `/admin/audit` with filters and CSV export (the export itself is audited) |
| Per-user API limit | Authenticated callers get `RateLimits:AuthenticatedRequestsPerMinute` (default 1200) requests per minute per account, sliding window, then 429. Existing per-IP limits on sign-in and public tracking are unchanged |
| Idempotent creates | `POST /shipments`, `POST /manifests` and `POST /invoices` accept an `Idempotency-Key` header. A retry with the same key and body returns the stored response (`Idempotency-Replayed: true`) instead of booking twice; same key with a different body → 422; still running → 409. Keys are per user and kept 24 hours. The Web forms send a key per form, so a double click books once |

### Logging and observability
- **JSON logs:** `Logging:Json=true` writes compact JSON (with trace and span ids) to the console; the container images turn it on. Otherwise a readable one-line format that includes the trace id.
- **OpenTelemetry:** off unless `OTEL_EXPORTER_OTLP_ENDPOINT` (or `OpenTelemetry:OtlpEndpoint`) is set. Exports traces (ASP.NET Core, HttpClient, SqlClient, SignalR) and metrics (ASP.NET Core, HttpClient, SqlClient, .NET runtime, and the app's own meter `CourierTracking`: `courier.tracking.lookups{outcome}`, `courier.shipments.booked`, `courier.notifications.attempts{channel,outcome}`, `courier.notifications.duration`). A Web page request and the API call it makes share one trace id.
- **Health:** the API's `/health/ready` now also checks that the proof-of-delivery folder is writable (without revealing the path).

### Performance (tested at 200,000 shipments)
A copy of the demo database was multiplied to 199,752 shipments and 1.21 million tracking events (January 2025 – December 2026). Median of repeated calls against the API (Release build, same machine, warm cache):

| Endpoint | Before | After |
|---|---:|---:|
| Dashboard, last 30 days | 424 ms | 97 ms |
| Dashboard, today | 324 ms | 83 ms |
| Twelve-month trends | 404 ms | 260 ms |
| Alerts (branch manager) | 166 ms | 39 ms |
| Shipment list, page 1 | 136 ms | 28 ms |
| Shipment list, page 500 | 621 ms | 193 ms |
| Shipment list, search by tracking number | 1,082 ms | 25 ms |
| Shipment list, branch manager | 257 ms | 68 ms |
| Delayed shipments report | 105 ms | 8 ms |
| Status breakdown | 48 ms | 8 ms |
| Pickup / delivery queues | ~1,160 ms | 63–259 ms |
| Staff list | 876 ms | 111 ms |

How: a filtered index over open shipments, covering indexes on booking and delivery dates, prefix search when the term looks like a tracking or reference number, grouped queries instead of per-row subqueries for branch performance and staff workload, and scalar subqueries instead of windowed joins for the queues. SLA on the trends chart is now counted in SQL using the business time zone's offset segments; it was cross-checked against an independent calculation for 12 months (about 105,000 deliveries, 0 differences). Free-text search (names, cities) still scans: about 0.9 s at this size.

### Deployment
- **`Dockerfile`** with three targets: `api`, `web` and `migrator` (an EF Core migration bundle). Images run as the non-root `app` user (UID 1654), listen on 8080 over HTTP, and contain no Development settings.
- **`deploy/compose.yaml`** runs SQL Server, creates the database and logins, applies migrations with a migrator login, re-applies grants, then starts the API and Web. Secrets come from `deploy/.env` (template: `deploy/.env.example`; git-ignored).
- **`database/11-least-privilege-logins.sql`**: `courier_migrator` (schema changes) and `courier_app` (read/write data only, cannot change the schema, cannot edit or delete audit entries or the migration history). Safe to run again; run it after every migration.
- **`.github/workflows/ci.yml`**: build with warnings as errors, vulnerable-package check, unit and architecture tests, integration tests against a SQL Server 2022 service container, a check that the model has no unmigrated changes, the idempotent migration script as an artifact, and the three images built (not pushed) with non-root and static-asset checks.

### Bugs found and fixed in this phase
- **Published Web app had no `blazor.web.js`** (found running the containers): pages rendered but nothing was interactive. The app now serves static assets with `MapStaticAssets`, and the project always references the framework's web assets (the SDK only adds them when `.razor` files exist at restore time, which a Docker restore layer does not have).
- **API Data Protection keys stayed in the container's home folder**, so a restarted API could not read what it had protected. Now stored in SQL like the Web app.
- **The audit page showed some field names wrongly** ("Receiver.IdentityNumber" lost "Id" in the middle of a word).

## 2. Verification (all actually run)

| Check | Result |
|---|---|
| `dotnet build -c Release -warnaserror` | 0 warnings, 0 errors |
| Unit tests | 269 passed |
| Architecture tests (layering, Razor code-behind) | 7 passed |
| Integration tests on SQL Server 2022 | 95 passed (idempotency, MFA sign-in, audit log, security headers, rate limits, SLA time zone, plus all earlier phases) |
| `dotnet list package --vulnerable --include-transitive` | none |
| EF model vs migrations | no pending changes |
| Browser, dev apps | admin pages, booking, theme menu: no console errors |
| Two-step verification, in the browser | set up, recovery codes, sign-in with wrong and right code, turn off |
| axe-core (WCAG 2.1 A/AA + best practice), light and dark | no violations on `/login`, `/login/mfa`, `/admin/audit`, `/account/security` (off, setup, recovery codes, on) |
| OpenTelemetry | both apps exported traces and metrics to a local OTLP receiver; shared trace id across Web → API |
| Containers, Production mode | compose run end to end; `/health/ready` healthy; sign in, book (double click → one shipment, one idempotency record), public tracking without phone or address, audit entry, cancel → public "Cancelled"; still signed in after replacing the Web container |
| Least-privilege login | `courier_app` can read and insert; cannot update or delete audit entries, alter or drop tables, change migration history or create users |
| CSP | 24 pages (public site, every portal page, a shipment page and its label) loaded with 0 CSP violations and 0 console errors |

The CI workflow file was validated as YAML but **has not been run on GitHub**.

## 3. Upgrading an existing installation

1. Back up the database. Stop both apps.
2. Apply the three new migrations (`Phase9AuditAndDataProtection`, `Phase9Idempotency`, `Phase9PerformanceIndexes`). They only add tables and indexes:
   ```bash
   dotnet ef database update --project src/CourierTracking.Infrastructure
   ```
   or give your DBA `dotnet ef migrations script --idempotent …` (run with `sqlcmd -I`). On the 200,000-shipment copy the index migration took under 5 seconds; on a much larger database, run it in a quiet period because index builds lock the `Shipments` table on Standard/Express editions.
3. If the apps use a restricted login, run `database/11-least-privilege-logins.sql` (it also makes the audit log append-only for the app login).
4. Start the API, then the Web app. Everyone is signed out once, because the key ring moves into the database.
5. Recommended production settings:
   - `Security__RequireMfaForRoles__0=Admin` (administrators must use two-step verification).
   - `DataProtection__CertificatePath` and `DataProtection__CertificatePassword` in **both** apps, with the same certificate.
   - `Logging__Json=true` if your log platform reads JSON.
   - `OTEL_EXPORTER_OTLP_ENDPOINT` to send telemetry to your collector.

## 4. Known limits
- **Two-step secrets** are stored by ASP.NET Core Identity in `AspNetUserTokens` without extra encryption; protect database backups accordingly. A code can be reused within its 30-second window.
- **One instance of each app**: rate limits and the tracking cache are in memory, SignalR has no backplane, and proof-of-delivery files are on local disk. Data Protection keys and idempotency are already shared through SQL.
- **Free-text search** takes about 0.9 s at 200,000 shipments; SQL Server full-text search would be the next step. The pickup queue takes about 250 ms at that size.
- **Compose uses HTTP** between containers and on the published port; put TLS on a reverse proxy in front and set `ReverseProxy__KnownProxies`.
- **Not tested:** a real OTLP backend (only a local receiver), the CI workflow on GitHub, Windows/IIS, Azure SQL, browsers other than Chromium, and screen readers.
- **Still not built** from the master specification: customers module (added in Phase 11), Super Admin and Customer roles, fine-grained permissions, configurable status tables, WhatsApp. (The reports module, Excel export and server-generated PDFs were added afterwards; see `PHASE_10_REPORTS.md`.)
