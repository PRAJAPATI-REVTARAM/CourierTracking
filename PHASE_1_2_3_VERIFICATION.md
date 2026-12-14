# Phases 1, 2 and 3 — re-verification against the master specification

Phases 1 (Architecture), 2 (Authentication) and 3 (Core shipment management) were built before Phase 4. This pass checked them against the master specification (§2, §3, §14, §15, §17, §18, §22). It fixed the defects found, added what was missing for production use, and lists what is still missing.

Everything below marked "verified" was actually run: .NET SDK 10.0.116, EF Core 10.0.16, SQL Server 2022 (Linux, Docker), Chromium via Playwright.

---

## 1. What was checked

| Area | Check | Result |
|---|---|---|
| Solution | 6 source and 3 test projects in `CourierTracking.slnx`, layered as §15 | OK |
| Layering | Domain/Application/Contracts reference no outer layer; Infrastructure references no host | OK (architecture tests) |
| Projects | Nullable enabled everywhere; warnings clean | OK |
| Packages | `dotnet list package --vulnerable --include-transitive` and `--deprecated` | None found |
| §2 stack | Serilog, health checks, migrations | **Missing — added** (2.1, 2.6, 2.7) |
| §15 layout | `docs/Architecture`, `Database`, `API`, `Deployment` | **Missing — added** |
| Identity | Password length 12, lockout after 5 failures (5 minutes) | OK, verified live and in tests |
| Sign-in | Anti-forgery on the staff sign-in form | **Defect — fixed** (2.2) |
| Sign-in | Rate limit on sign-in | **Missing — added** (2.3) |
| Session | Cookie lifetime vs the 8-hour API token | **Defect — fixed** (2.4) |
| Revocation | Locking a user or changing role/branch stops their API token | OK (existing tests, plus new refresh-token test) |
| Bootstrap | Roles and first admin outside Development | **Defect — fixed** (2.5) |
| §17 | `POST /api/v1/auth/login`, `/refresh`, `/logout` | **Missing — added** (2.8) |
| Authorization | Every role against every policy | **Untested — role matrix added** (§3) |
| Schema | Tables, keys, unique `TrackingNumber` index, `rowversion`, decimal precision, restrict deletes | OK (see `docs/Database`) |
| Migrations | Checked-in EF Core migrations | **Missing — added** (2.1) |
| Tracking numbers | Unique under concurrency; format | Unique: OK (existing concurrent test). Format hard-coded: **made configurable** (2.9) |
| Shipment CRUD | Create, edit with concurrency check, cancel, validation, branch isolation | OK (existing tests) |
| Errors | Malformed requests | **Defect — fixed** (2.10) |
| Transport | HSTS in the API outside Development | **Missing — added** (2.11) |

---

## 2. Defects fixed and additions

### 2.1 No database migrations (high)
The schema was created by `EnsureCreated` in Development and by hand-written scripts for upgrades. The README told users to generate migrations themselves, so production had no reviewed way to create or evolve the database.
- Added `InitialCreate` (the full Phase 1–7 schema) and `AddApiRefreshTokens`, plus `DesignTimeDbContextFactory` and a pinned `dotnet-ef` tool (`dotnet-tools.json`).
- Added `database/10-adopt-ef-migrations.sql` for existing databases. It records `InitialCreate` as applied and refuses to run on anything older than Phase 7.
- **Development** applies migrations on start. It also adopts an existing `EnsureCreated` database automatically: this happened to the running demo database, which was adopted without losing data.
- **Other environments** never change the schema. If a migration is pending, the Web app logs what to run and exits with code 1.
- The integration tests now build their database from the migrations, so every test run checks them.
- **Verified**: a database built from the migrations is identical to one built by `EnsureCreated` (522-line schema comparison: tables, columns, types, keys, indexes, defaults). A Phase 7 database upgraded with scripts 04–09, then script 10, then `database update` is identical to a fresh migrated one (540 lines). `has-pending-model-changes` reports none. The idempotent script applies, re-applies cleanly, and gives the same schema (run with `sqlcmd -I`).

### 2.2 Login CSRF (high)
`/auth/login` read the form by hand, so the anti-forgery token the page renders was never checked. **Verified before the fix**: a cross-site style POST without a token signed the browser in (302 + auth cookie). Another site could have signed a staff member's browser in to an account of the attacker's choosing. Sign-out had the same gap.
- Both endpoints now validate the token. A missing or stale token on sign-in returns to the form with "The sign-in form expired". On sign-out it returns 400.
- **Verified live**: no token → `/login?expired=1` and no cookie; with token → signed in; sign-out without token → 400 and still signed in; browser sign-in and sign-out through the profile menu still work, with no console errors.

### 2.3 No sign-in rate limit (medium)
Lockout protected each account, but one client could try passwords across many accounts. The portal sign-in now allows `Security:LoginAttemptsPerWindow` (10) attempts per `Security:LoginWindowSeconds` (300) per client IP, then shows "Too many sign-in attempts". **Verified live** (the 11th attempt was refused).

### 2.4 Cookie outlived the API token (medium)
The cookie used the defaults (14 days, sliding) while the API token inside it lasts 8 hours. After 8 hours staff appeared signed in, but every page failed. The cookie now lasts 8 hours, not sliding, so the user is sent to sign in again.

### 2.5 Production had no roles and no way to create the first administrator (high)
Roles, location masters, billing settings, templates and the `COURIER_ADMIN_*` administrator were all created only in Development. A production database therefore had no roles, and nobody could sign in. `DatabaseBootstrapper` now does this in every environment; each step only adds what is missing. An existing administrator account is never modified. Demo users and shipments remain Development-only.
- **Verified** in Production mode on an empty database:
  - Before migrations: start refused with a clear message.
  - After migrations: 4 roles, the administrator, 109 cities, 36 templates and billing settings were created, with no demo data.

### 2.6 Health check did not check the database (low)
`/health` always answered OK. Both apps now have `/health/live` (process) and `/health/ready` (database, via `Microsoft.Extensions.Diagnostics.HealthChecks.EntityFrameworkCore` 10.0.16). `/health` is kept as liveness.

### 2.7 No structured logging (low; §2 lists Serilog)
Added `Serilog.AspNetCore` 10.0.0 to both apps. It is configured from the `Serilog` section and adds request logging. Version 10.0.0 was chosen because 11.x depends on Microsoft.Extensions 11.

### 2.8 API sign-in endpoints missing (§17)
Added `POST /api/v1/auth/login`, `/refresh` and `/logout` for API clients. The Blazor portal keeps its cookie.
- Login returns a 15-minute access token and a 14-day refresh token.
- Only a SHA-256 hash of each refresh token is stored (new table `ApiRefreshTokens`).
- Each refresh token works once. Presenting a used one revokes every token from that sign-in (theft detection).
- Locking the account, resetting its password or changing its role ends both tokens.
- All failures return the same 401. The endpoints are rate-limited per IP.

### 2.9 Tracking number prefix hard-coded
§4 says the format must be configurable. Added `TrackingNumber:Prefix` (2–6 capital letters, default `CRX`) and `TrackingNumber:SequenceDigits` (5–9, default 6), both checked at startup. Uniqueness still comes from the locked annual counter plus the unique index.

### 2.10 Missing query value gave a 500 (low)
Found by the new tests: `GET /api/v1/operations/run-sheet` without `agentId` returned "An unexpected error occurred" in Development. This happens because minimal APIs throw instead of answering 400 in Development. The exception handler now answers 400 in every environment.

### 2.11 No HSTS in the API
The Web app sent HSTS outside Development; the API did not. Both do now.

### Also verified
The read/write-only database login in `docs/Deployment` was tested: both apps ran in Production mode with `db_datareader` + `db_datawriter` only. Sign-in, branch creation and two bookings (tracking counter, pricing, outbox) worked.

---

## 3. Tests

| Suite | Before | Now | Added |
|---|---|---|---|
| Unit | 205 | 217 | Tracking number format and its validation |
| Architecture | 7 | 7 | — |
| Integration (SQL Server) | 51 | 77 | API sign-in (success, generic failures, lockout, refresh rotation and reuse, sign-out, account lock), health checks, missing query value, sign-in rate limit, and a role matrix: 17 endpoints × 4 roles + anonymous |

All 301 pass. Integration tests need `COURIER_TEST_SQL`; without it they are reported as skipped, not passed.

---

## 4. Still missing (not built in this pass)

These are larger features from the specification. They were not done in a verification pass:

| Spec | Gap |
|---|---|
| §3 | **Super Admin** and **Customer** roles. Admin currently has full access; customers track anonymously only |
| §3, §14 | **Fine-grained permissions** (`Permissions`, `RolePermissions`); authorization is role-based |
| §14 | **UserBranches**: one branch per user |
| §7, §14 | **Configurable status master**: statuses and transitions are in code, not tables, so colours/visibility/sequence cannot be edited at runtime |
| §14 | **ShipmentPackages**: one package line per shipment (with a count), not several package lines |
| §10, §14 | **Customers** module and saved addresses |
| §14, §18 | **AuditLogs** table: tracking events record who and where, but other changes (staff, billing settings) are not audited centrally |
| §18 | **MFA** |
| §2 | **MediatR** not used (plain services; see `docs/Architecture`). **Redis** not used: one instance per app is the supported deployment |
| §2 | Public pages use interactive server rendering, not static SSR |

---

## 5. What you need to do

- **Existing database:**
  1. Back it up and stop both apps.
  2. Run any of scripts 04–09 it has not had.
  3. Run `database/10-adopt-ef-migrations.sql` once.
  4. Run `dotnet tool restore` and `dotnet ef database update --project src/CourierTracking.Infrastructure`.

  In Development, step 3 happens automatically on start.
- **Production:** set `COURIER_ADMIN_EMAIL` and `COURIER_ADMIN_PASSWORD` for the first start, then remove them. Set a real `Jwt:SigningKey`. Never set `Database:ApplyMigrationsOnStartup=true` with a least-privilege login.
- **Staff will be signed out** once after upgrading, because cookies are now limited to 8 hours.
- **API clients** (scripts, integrations) can now sign in with `/api/v1/auth/login` instead of needing a token minted by the Web app.

## 6. Not tested
Windows/IIS hosting, SQL Server with Windows authentication, Azure SQL, and browsers other than Chromium. Running several instances of either app is also untested; it is not supported yet.
