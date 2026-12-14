# API

`CourierTracking.Api`, minimal APIs under `/api/v1`. JSON in and out; errors are RFC 7807 ProblemDetails (validation errors include an `errors` object keyed by field). OpenAPI is served at `/openapi/v1.json` in Development only.

## Authentication

| Endpoint | Body | Result |
|---|---|---|
| `POST /api/v1/auth/login` | `{ "email", "password", "code"? }` | 200 `{ accessToken, accessTokenExpiresUtc, refreshToken, refreshTokenExpiresUtc, tokenType }`; 401 on any failure (same message for wrong password, unknown or locked account) |
| `POST /api/v1/auth/refresh` | `{ "refreshToken" }` | 200 new pair; the old refresh token stops working. Presenting a used token again revokes every token from that sign-in |
| `POST /api/v1/auth/logout` | `{ "refreshToken" }` | 204; revokes every token from that sign-in |

Send `Authorization: Bearer <accessToken>` on other calls. Access tokens last `ApiAuth:AccessTokenMinutes` (15); refresh tokens `ApiAuth:RefreshTokenDays` (14). Locking an account, resetting its password or changing its role or branch rejects its tokens within 30 seconds. The three endpoints share a limit of `ApiAuth:AttemptsPerWindow` (10) requests per `ApiAuth:WindowSeconds` (300) per client IP, then 429. Five wrong passwords lock the account for 5 minutes.

**Two-step verification.** If the account uses it, a login without `code` answers 401 with `"mfaRequired": true`; send the request again with the 6-digit code from the authenticator app, or a recovery code, in `code`. An account whose role must use two-step verification (`Security:RequireMfaForRoles`) but has not set it up gets 403 and must set it up in the staff portal first.

Example:
```bash
curl -s -X POST https://localhost:7282/api/v1/auth/login -H 'Content-Type: application/json' -d '{"email":"staff.ggn@courier.local","password":"Staff@12345!"}'
```

## Endpoints and roles

Roles: **A** Admin, **M** BranchManager, **S** Staff, **D** DeliveryAgent. Non-admins are further limited to their branch, and delivery agents to shipments assigned to them. Opening a shipment outside your scope answers 404; acting on one answers 403.

| Area | Endpoints | Roles |
|---|---|---|
| Public tracking | `GET /api/v1/tracking/{trackingNumber}`, hub `/hubs/tracking` | anonymous, rate-limited |
| Shipments | `GET /shipments`, `GET /shipments/export`, `GET /shipments/{id}` (list and export take `customerId`) | all, scoped |
| | `POST /shipments`, `PUT /shipments/{id}` | A M S |
| | `POST /shipments/{id}/cancel`, `PUT /shipments/{id}/assignment`, `PUT /shipments/{id}/branch` | A M |
| Shipment events | `POST /shipments/{id}/pickup`, `/pickup-failed` | A M S |
| | `POST /shipments/{id}/receive`, `/hold`, `/resume`, `/return`, `/return-complete` | A M |
| | `POST /shipments/{id}/dispatch` | A M |
| | `POST /shipments/{id}/out-for-delivery`, `/retry-delivery`, `/failed-delivery`, `/otp/resend` | A M D |
| | `POST /shipments/{id}/pod`, `POST/DELETE /shipments/{id}/pod-files…` | A M D |
| Operations | `GET /operations/queue`, `GET /operations/run-sheet` | all, scoped |
| | `POST /operations/pickups/schedule`, `POST /operations/deliveries/start-run` | A M |
| Manifests | `/manifests…` (create, add/remove items, dispatch, receive, close, cancel) | A M |
| Dashboard | `GET /dashboard`, `GET /dashboard/billing`, `GET /dashboard/trends?months=1–24` | A M |
| Signed-in user | `GET /me/alerts` (bell counts, within the caller's scope), `GET/PUT /me/preferences` (theme: light, dark, system) | all |
| Two-step verification | `GET /me/mfa`, `POST /me/mfa/setup`, `/enable`, `/disable`, `/recovery-codes` (each change needs a current code) | all |
| Customers | `GET /customers?q&type&status&branchId&page&pageSize`, `GET /customers/lookup?q` (open accounts for the booking picker), `GET /customers/{id}`, `GET /customers/{id}/activity`, `POST /customers` (idempotent), `PUT /customers/{id}`, `POST/PUT/DELETE /customers/{id}/addresses…`, `POST /customers/{id}/notes` | A M S (branch accounts and company-wide accounts; another branch's account answers 404) |
| | `PUT /customers/{id}/status` (hold or release: A, or the home branch's manager; close or reopen: A), `PUT /customers/{id}/terms`, `PUT /customers/{id}/rates` | A, except hold/release as stated |
| Reports | `GET /reports` (catalog, with each report's filters and their allowed values), `GET /reports/{kind}?from&to&branchId&status&serviceType&paymentMode&codStatus&returnReason&role&groupBy&includeVoid&search&page&pageSize`, `GET /reports/{kind}/export?format=csv\|xlsx\|pdf&…` | A M (managers: own branch only; `audit-activity` is A only) |
| Audit log | `GET /audit-logs?from&to&category&action&entityType&entityId&userId&q&page&pageSize`, `GET /audit-logs/filters`, `GET /audit-logs/export` (CSV) | A |
| Branches | `GET /branches`, `GET /branches/{id}` | A M |
| | `POST /branches`, `PUT /branches/{id}` | A |
| Staff | `GET /staff` | A M (managers: own branch, read-only) |
| | `POST /staff`, `PUT /staff/{id}`, `POST /staff/{id}/lock`, `POST /staff/{id}/reset-password`, `POST /staff/{id}/mfa/reset` | A |
| Locations | `GET /locations/countries`, `/states`, `/cities` | all |
| | `POST /locations/cities` | A |
| Billing | `POST /billing/quote` | A M S |
| | `GET /invoices…`, `POST /invoices`, `POST /invoices/{id}/payments`, `GET /shipments/{id}/charges` | A M S |
| | `PUT /shipments/{id}/charges`, `/charges/reprice`, `POST /invoices/{id}/void`, `GET /cod`, `POST /cod/deposit`, `GET /billing/rate-cards` | A M |
| | `GET/PUT /billing/settings`, `POST/PUT /billing/rate-cards`, `POST /cod/remit` | A |
| Notifications | `/notifications/templates…`, `/notifications/messages…`, `/notifications/opt-outs…` | A |
| | `GET /shipments/{id}/notifications` | A M |
| Health | `GET /health`, `/health/live`, `/health/ready` (database and proof-file storage) | anonymous |

The role column is checked by `tests/CourierTracking.IntegrationTests/AuthAndAuthorizationApiTests.cs` for a representative endpoint of each policy.

## Reports

- `kind` is one of `daily-bookings`, `shipment-status` (alias `shipments`), `pending-deliveries`, `delayed-shipments`, `returns`, `delivery-performance`, `branch-performance`, `staff-performance`, `revenue`, `cod-collections`, `tax`, `customer-shipments`, `audit-activity`. Unknown kinds answer 404.
- Dates are business-local days (`Operations:TimeZone`) as `yyyy-MM-dd`. No dates: the last 30 days. Only `from`: up to today. Only `to`: that day. At most 366 days, no future end. Snapshot reports (pending, delayed) ignore dates.
- List filters take the names listed in the catalog's `choices` (e.g. `serviceType=SameDay`); numbers are rejected. Filters a report does not offer are ignored. `pageSize` 1–200, default 50.
- The result has typed columns (`text`, `integer`, `decimal`, `money`, `percent`, `date`, `datetime`), rows of invariant strings (`1234.50`, `95.4`, `2026-12-01`, `2026-12-01 14:05` local time), totals over **every** matching row, summary figures and a note on how figures are counted.
- Branch managers always get their own branch whatever `branchId` says; an administrator's unknown `branchId` answers 404.
- Exports contain every matching row: CSV and Excel up to 50,000 rows, PDF up to 5,000; over the limit the answer is 400 with the row count. CSV and Excel cells are never formulas (text that starts with `=`, `+`, `-` or `@` is neutralised). Each export is written to the audit log (`Exported`, record type `Report`) without the data.

## Idempotent creates

`POST /shipments`, `POST /manifests` and `POST /invoices` accept an optional `Idempotency-Key` header (any unique string up to 100 characters, e.g. a GUID per form or per message). Keys are per user and kept for 24 hours.

| Retry with the same key | Answer |
|---|---|
| Same body, first request finished | The stored status, body and `Location`, plus `Idempotency-Replayed: true`. Nothing is created again |
| Same body, first request still running | 409 |
| Different body or endpoint | 422 |
| First request failed (4xx/5xx) | The key is released; the retry runs normally |

Requests without the header behave as before.

## Rate limits and headers

- Sign-in endpoints: `ApiAuth:AttemptsPerWindow` per client IP (see above). Public tracking: the `PublicTracking` limits per IP.
- Every authenticated caller: `RateLimits:AuthenticatedRequestsPerMinute` (default 1200) per account, sliding one-minute window. Above it: 429 with `Retry-After`.
- Every response carries `X-Content-Type-Options: nosniff`, `X-Frame-Options: DENY`, `Referrer-Policy: no-referrer` and `Content-Security-Policy: default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'`. Authenticated responses are `Cache-Control: no-store` unless the endpoint sets its own caching. HSTS outside Development.

## Status codes

200/201/204 success · 400 validation (field errors) · 401 not signed in or token revoked · 403 role or scope not allowed · 404 not found (or not visible to you) · 409 business rule, stale `rowVersion` or idempotent request still running · 422 `Idempotency-Key` reused with a different request · 429 rate limit (with `Retry-After`) · 503 database unavailable · 500 unexpected (details logged, not returned).
