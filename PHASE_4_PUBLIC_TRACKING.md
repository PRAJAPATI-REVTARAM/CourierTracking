# Phase 4 — Public Tracking (master specification §4, Phase 4)

> **Numbering note.** The earlier `PHASE_4_UPDATE.md` in this repository covers pickup, dispatch, delivery and POD,
> which is **Phase 6** in the master specification. This document is master-spec **Phase 4 — Public Tracking**:
> tracking API, tracking search page, tracking timeline and the public tracking DTO.

## 1. Requirement understanding

Customers enter or paste a tracking number, without logging in, and see:
summary (number, status, booking date, origin/destination city, delivered date, last updated), a visual milestone
stepper, a chronological event timeline with icons and completed/current/pending states, exception states, and
friendly errors (invalid, not found, unavailable, updates pending, rate limited). New events must appear without
reloading (SignalR). Anonymous tracking must never expose names, addresses, phone numbers, signatures, staff
identities or internal notes.

## 2. What was wrong before this phase (found while implementing and testing)

| # | Problem | Impact | Fix |
|---|---------|--------|-----|
| 1 | Public tracking page called the API through `CourierApiAuthorizationHandler`, which **throws for anonymous users**; a catch-all hid it | Every anonymous visitor saw "We couldn't find that shipment" | New anonymous `IPublicTrackingApi` Refit client with no auth handler |
| 2 | Public DTO included raw operator event descriptions | POD event `"Delivered to {recipient name}"` and any operator notes were public | Public text is standardised per status (`TrackingStatusCatalog`); the read model never loads names or descriptions |
| 3 | API rate-limited by `RemoteIpAddress`, but all visitors reach it via the Web server | All customers shared **one** 30/min allowance | Web forwards the visitor IP (`X-Forwarded-For`), API honours it only from known proxies |
| 4 | `TrackingEvent.Id` is set in the domain, so EF Core (≥3.0) treated new events added via `Shipment.Events` as existing and issued an `UPDATE` | **Pickup / dispatch / out-for-delivery / failed-delivery / POD failed** with `DbUpdateConcurrencyException` (the "concurrency" errors in earlier fix notes) | `ValueGeneratedNever()` on `TrackingEvent.Id` — no schema change |
| 5 | `TrackingSequences.Year` (int key) became an `IDENTITY` column | Fresh Development database seed crashed; **the first shipment booked each calendar year fails** (SQL 544) | `ValueGeneratedNever()` + `database/06-tracking-sequence-identity-fix.sql` for existing databases |
| 6 | Concurrent bookings under `SERIALIZABLE` both took shared locks on the counter row, then deadlocked | One of two simultaneous bookings failed with HTTP 500 | Counter row read `WITH (UPDLOCK, HOLDLOCK)` so bookings queue instead of deadlocking |
| 7 | Packages pinned at 10.0.0 carried published advisories (NU1902/NU1903) | Known vulnerable dependencies | All Microsoft packages → 10.0.16; `Microsoft.Bcl.Cryptography` pinned to 10.0.16 |

Items 4–6 were each reproduced against SQL Server 2022 before fixing and are covered by integration tests.

## 3. Architecture and design decisions

```
Browser ──(Blazor circuit)──► Web: /track/{number}
                                │  PublicTrackingClient ──HTTP + X-Forwarded-For──► API GET /api/v1/tracking/{n}
                                │                                                      PublicTrackingService
                                │                                                       ├─ TrackingNumber.TryNormalize (Domain)
                                │                                                       ├─ TrackingLookupThrottle (per visitor + anti-enumeration)
                                │                                                       ├─ IMemoryCache (15 s, evicted on change)
                                │                                                       └─ IPublicTrackingReader → SQL (projection only)
                                └─ TrackingLiveUpdates (singleton) ◄──SignalR /hubs/tracking── TrackingHub
                                                                          ▲
                        Operator action → ShipmentWriter (commit) → ITrackingUpdateNotifier → push public DTO to group
```

* **Privacy by construction.** `TrackingSnapshot` (Application) has no name/description fields and
  `PublicTrackingReader` selects only public columns, so personal data cannot reach the public DTO by accident.
  Customer-facing wording lives in `TrackingStatusCatalog`.
* **Clean Architecture.** Use case, rules and ports live in `Application/Features/Tracking`; EF Core lives in
  `Infrastructure/Persistence`; HTTP/SignalR live in the API; Blazor in the Web host. Enforced by architecture tests.
* **Stages are never inferred.** The stepper only marks a stage reached if a matching event was recorded.
  Hub-level stages (Received at Origin Hub, Arrived at Destination Hub, Pickup Scheduled) and the extra exception
  statuses (On Hold, Address Issue, Lost, Damaged…) slot into `TrackingStatusCatalog` once Phase 6 records them;
  unknown future statuses already get a neutral fallback.
* **Real-time without false claims.** Pushes carry the same public DTO as the REST endpoint. The page says
  "Live — new updates appear automatically" only while actually connected, otherwise "Showing the latest recorded
  event". No GPS/vehicle location is shown or implied.
* **One hub connection for the whole Web tier.** `TrackingLiveUpdates` reference-counts subscriptions and
  authenticates with a 1-hour service JWT (role `TrackingRelay`) minted from the existing shared signing key;
  only that role is exempt from the per-connection subscription cap (20) applied to anonymous hub clients.
* **Single API call per page load.** The .NET 10 `[PersistentState]` attribute carries the prerendered result into
  the interactive circuit, so the API is not called twice (which would also double-charge the visitor's rate limit).
* **Progressive enhancement.** The search box is a real `GET /track?q=` form; without JavaScript (or before the
  circuit connects) the server canonicalises to `/track/{number}` and renders the result.

## 4. Database

No schema change is required for Phase 4. Lookup uses the existing unique index `IX_Shipments_TrackingNumber` and
`IX_TrackingEvents_ShipmentId_OccurredUtc`, in one round trip with `AsNoTracking` projection.

**Existing databases:** run `database/06-tracking-sequence-identity-fix.sql` once (back up first, stop the apps).
It is idempotent and preserves all counter rows. New Development databases are created correctly by `EnsureCreated`.

## 5. Files

```
global.json                                         SDK band + Microsoft.Testing.Platform runner (required for xUnit v3 on .NET 10)
database/06-tracking-sequence-identity-fix.sql      Existing-database fix for problem 5
src/CourierTracking.Domain/TrackingNumber.cs        Normalisation/validation rules
src/CourierTracking.Contracts/TrackingDtos.cs       PublicTrackingDto (v1-compatible superset), event/stage DTOs, problem codes
src/CourierTracking.Contracts/TrackingHubContract.cs
src/CourierTracking.Contracts/Api/IPublicTrackingApi.cs
src/CourierTracking.Application/Features/Tracking/  Catalog, projection, snapshot, ports, options, throttle, service, RetryAfterText
src/CourierTracking.Infrastructure/Persistence/PublicTrackingReader.cs
src/CourierTracking.Infrastructure/Services.cs      AddPublicTracking(); ShipmentWriter notifies after commit; booking lock fix
src/CourierTracking.Infrastructure/AppDbContext.cs  Fixes for problems 4 and 5
src/CourierTracking.Api/Tracking/                   PublicTrackingEndpoints, TrackingHub, SignalRTrackingUpdateNotifier
src/CourierTracking.Api/Middleware/ApiExceptionHandler.cs   IExceptionHandler → ProblemDetails (503 for DB outages)
src/CourierTracking.Web/Services/                   ApiTokenFactory, PublicTrackingClient, TrackingLiveUpdates, TrackingTimeFormatter, PublicSiteOptions
src/CourierTracking.Web/Components/Pages/Public/Track.razor
src/CourierTracking.Web/Components/Pages/Home.razor (rebuilt: hero, milestones, features, stats, coverage, testimonials, FAQ)
src/CourierTracking.Web/Components/Tracking/        SearchBox, Summary, Progress, Timeline, StatusBadge, StateMessage, Skeleton
src/CourierTracking.Web/Components/Shared/Icon.razor  Inline SVG icon set
src/CourierTracking.Web/wwwroot/css/tracking.css    Design system for tracking + homepage (light/dark, responsive, reduced motion)
tests/CourierTracking.UnitTests/                    40 tests
tests/CourierTracking.IntegrationTests/             9 tests (real SQL Server)
tests/CourierTracking.ArchitectureTests/            5 tests
```

Removed: `src/CourierTracking.Application/TrackingService.cs` (replaced by `PublicTrackingProjection`).

## 6. NuGet packages

| Project | Package | Version |
|---|---|---|
| Application | Microsoft.Extensions.Caching.Abstractions, Logging.Abstractions, Options; System.Threading.RateLimiting | 10.0.16 |
| Infrastructure | EF Core SqlServer/Design, Identity.EntityFrameworkCore, Caching.Memory, Options.DataAnnotations | 10.0.16 |
| Api | Microsoft.AspNetCore.OpenApi, Authentication.JwtBearer, Microsoft.Bcl.Cryptography | 10.0.16 |
| Web | Microsoft.AspNetCore.SignalR.Client 10.0.16; Refit.HttpClientFactory 9.0.2 | |
| Tests | xunit.v3 4.0.4, xunit.runner.visualstudio 4.0.2, Microsoft.NET.Test.Sdk 18.13.0, Microsoft.AspNetCore.Mvc.Testing 10.0.16 | |

## 7. Configuration

**API `PublicTracking`** — `LookupsPerWindow` (30) / `LookupWindowSeconds` (60); `MaxNotFoundPerWindow` (10) /
`NotFoundWindowSeconds` (600) — after 10 misses a client is blocked for the window; `CacheSeconds` (15);
`MaxSubscriptionsPerConnection` (20). Validated at startup.

**Both hosts `ReverseProxy:KnownProxies`** — IP addresses allowed to set `X-Forwarded-For`. Loopback is trusted by
default (Web and API on one machine). **In production, list the Web server's address in the API's setting**, and the
load balancer's address in the Web's setting; otherwise all visitors share one rate-limit partition.

**Web `PublicTracking:LiveUpdates:Enabled`** (true). **Web `PublicSite`** — `CompanyName`, `DisplayTimeZone`
(`Asia/Kolkata`), `DisplayTimeZoneLabel` (`IST`), support contact, and `Stats` / `Testimonials` / `CoverageCities`.
Production ships these lists **empty** (sections hidden) so only real, approved figures and quotes are published;
`appsettings.Development.json` contains clearly labelled samples.

## 8. API

`GET /api/v1/tracking/{trackingNumber}` — anonymous. `200` `PublicTrackingDto`; `400` `invalid_tracking_number`;
`404` `shipment_not_found`; `429` `rate_limited` + `Retry-After`; `503` `tracking_unavailable`. All errors are
`application/problem+json` with a stable `code` and `traceId`, never exception text. Headers:
`Cache-Control: no-store`, `X-Robots-Tag: noindex, nofollow`. Documented in OpenAPI (`/openapi/v1.json`, Development).

`/hubs/tracking` (SignalR) — `Subscribe(trackingNumber)`, `Unsubscribe(trackingNumber)`; client receives
`TrackingUpdated(PublicTrackingDto)`. Subscribing never reveals whether a shipment exists. New connections are
rate-limited per client (30/min on `negotiate`).

The response is a JSON-compatible superset of the previous v1 shape (`trackingNumber`, `status`, `originCity`,
`destinationCity`, `bookedUtc`, `deliveredUtc`, `events[].status/location/description/occurredUtc` are unchanged
in name and type). `events[].description` now carries standardised public text instead of operator notes.

## 9. Blazor UI

Routes: `/` (homepage with tracking search), `/track`, `/track/{number}` (shareable; `noindex`). Legacy links
`/?id=` and `/track?id=` redirect. The staff "Track" links in Shipments and Create Shipment now open `/track/{number}`.
Accessibility: labelled search with inline validation and `aria-invalid`, `aria-live` announcements for results and
live updates, `aria-current="step"` on the active milestone, focus moved to the page heading on navigation,
`prefers-reduced-motion` respected, full keyboard use. Times are shown in the configured zone with a label.

## 10. Testing

```bash
dotnet test --solution CourierTracking.slnx
```

Integration tests need SQL Server; without it they are reported as **skipped**:

```powershell
$env:COURIER_TEST_SQL='Server=localhost\SQLEXPRESS;Trusted_Connection=True;TrustServerCertificate=True'
dotnet test --solution CourierTracking.slnx
```

Each integration fixture creates and drops its own `CourierTracking_IT_<guid>` database.

## 11. Verification performed for this delivery

Run in a Linux container with .NET SDK 10.0.116 and SQL Server 2022 (Developer, Docker):

* `dotnet build CourierTracking.slnx` — 0 errors, 0 warnings (including NuGet audit).
* `dotnet test` — **54 passed** (40 unit, 9 integration against SQL Server, 5 architecture); integration suite
  re-run 3× to check for flakiness. Without `COURIER_TEST_SQL`, the 9 integration tests report as skipped.
* Both hosts run against a fresh database created by `EnsureCreated` + Development seed.
* Browser (Playwright/Chromium): homepage search with pasted `crx-2026-000002` → `/track/CRX2026000002`; booked,
  in-transit, out-for-delivery, delivered, failed-attempt, not-found, invalid-input, API-stopped and no-JavaScript
  paths; dark mode; iPhone 13 viewport; staff login → shipments list → manage page (regression). No console errors.
* Live: with a customer page open, operator actions through the API (create → assign → pickup → dispatch →
  out-for-delivery → failed attempt) appeared on the page in 31–97 ms each, without reload; the page HTML
  contained none of the sender/receiver names or operator notes.

Not verified here: Windows/IIS hosting, SQL Server Express with Windows authentication, Redis, multi-instance
deployment.

## 12. Security and performance notes

* Anti-enumeration: per-visitor lookup limit plus a separate not-found budget; misses are not cached, hits are
  cached for 15 s and evicted on every shipment change.
* Throttle counters and cache are in-memory per API instance. With several API instances, enforce an equivalent
  limit at the gateway or move counters to Redis (and use a SignalR backplane so pushes reach every instance).
* Push notifications are best-effort after commit (they never roll back an operation). A durable outbox is part of
  the notifications phase.
* Operators should enter hub/city names in event *location* (shown publicly), not addresses.

## 13. Known gaps (deliberately not faked)

* **Service type, package count and estimated delivery date** are listed in §4 but are not yet captured by the
  shipment model or booking form (master Phase 3 scope). They are not shown rather than shown as placeholders;
  add them to `Shipment`, `TrackingSnapshot` and the DTO when the booking form is expanded.
* Global render mode is still Interactive Server for all pages (inherited); moving public pages to static SSR with
  an interactive island for live updates is a later refactor that touches every admin page.
* Theme choice is still not persisted (inherited from the layout).
