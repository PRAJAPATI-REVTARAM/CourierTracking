# Architecture

A modular monolith with Clean Architecture layers, deployed as two web apps that share one SQL Server database.

```
                 Browser (staff portal, public site)
                          │  cookie sign-in
                          ▼
              CourierTracking.Web  (Blazor Web App, Interactive Server)
                          │  HTTPS + JWT (Refit client ICourierApi)
                          ▼
API clients ───────▶ CourierTracking.Api  (minimal APIs, SignalR hub /hubs/tracking)
 (POST /api/v1/auth/login)│
                          ▼
                    SQL Server (EF Core 10, migrations)
```

## Projects and allowed dependencies

| Project | Contains | May depend on |
|---|---|---|
| `CourierTracking.Domain` | Entities, value objects, status rules, pricing and invoice rules | nothing |
| `CourierTracking.Contracts` | Request/response DTOs, Refit interfaces shared by API and Web | nothing |
| `CourierTracking.Application` | Use cases, validators (FluentValidation), options, abstractions | Domain, Contracts |
| `CourierTracking.Infrastructure` | `AppDbContext`, migrations, Identity store, queries, file storage, email/SMS providers, background jobs | Domain, Application |
| `CourierTracking.Api` | Endpoints, authorization policies, JWT validation, SignalR hub, exception handler | Infrastructure, Contracts |
| `CourierTracking.Web` | Blazor pages (`.razor` + `.razor.cs`), cookie sign-in, Refit client | Infrastructure (Identity + bootstrap only), Application, Contracts |

`tests/CourierTracking.ArchitectureTests` fails the build's test run if Domain, Application or Contracts reference an outer layer, if Infrastructure references a host, or if a `.razor` file contains `@code`, `@functions` or `@inject`.

## Request flow

- **Staff portal.** The Web app signs staff in with an Identity cookie and, at sign-in, mints an 8-hour JWT that it stores in the cookie. Every portal call goes to the API with that JWT. The API checks the signature, the role policy, and that the account's security stamp has not changed (lock, password reset, role or branch change), then applies branch and assignment checks per request (`OperatorScope`).
- **API clients.** `POST /api/v1/auth/login` returns a 15-minute access token and a refresh token (stored hashed, single use, rotated on refresh, family revoked on reuse).
- **Public tracking.** The Web app calls the anonymous `GET /api/v1/tracking/{number}`, which returns a public-safe DTO only, and follows live updates through the SignalR hub.

## Cross-cutting

| Concern | Where |
|---|---|
| Errors | `ApiExceptionHandler` (IExceptionHandler) → ProblemDetails; internal details are logged, not returned |
| Logging | Serilog (`Serilog` section for levels; `Logging:Json` for JSON console output with trace ids); request logging middleware in both apps |
| Telemetry | OpenTelemetry traces and metrics over OTLP when an endpoint is configured (`Infrastructure/Observability/Telemetry.cs`); app meter `CourierTracking` (`Application/Common/CourierMetrics.cs`) |
| Health | `/health/live` (process), `/health/ready` (database; API also proof-file storage) in both apps |
| Rate limiting | Public tracking and hub connections (API), API sign-in (API), every signed-in account (API), portal sign-in (Web) |
| Security headers | `Web/Services/SecurityHeaders.cs` (CSP `script-src 'self'`), `Api/Middleware/ApiSecurityHeaders.cs` (deny-all CSP, no-store) |
| Audit | `AuditSaveChangesInterceptor` writes `AuditLogs` rows in the same transaction as audited changes (rules in `AuditRules`); `AuditTrail` records security events |
| Keys | Data Protection key ring in SQL (`Infrastructure/Security/DataProtectionSetup.cs`), separate application names per app |
| Two-step verification | `MfaService` (TOTP on Identity), `MfaSetupGate` for roles that must use it |
| Idempotency | `IdempotencyFilter` on create endpoints; records in `IdempotencyRecords`, removed by `ExpiredRecordCleanup` |
| Concurrency | `rowversion` on shipments; serializable counter for tracking and document numbers |
| Reports | Catalog, filters and cell formats in `Application/Features/Reports`; SQL aggregation queries in `Infrastructure/Reports/ReportService*.cs` (grouping and paging in SQL, business-local days via an offset `CASE`); file writers `CsvReportWriter`, `XlsxReportWriter` (Open XML SDK) and `PdfReportWriter` (PDFsharp-MigraDoc 6.2, MIT; fonts embedded from `Infrastructure/Reports/Fonts`, SIL OFL) |
| Customers | Rules in `Domain/Customers.cs` (`CustomerPricing`, `CustomerCredit`); `Infrastructure/Customers/CustomerService.cs` (writes, `CustomerScope` access rules, credit check used by booking) and `CustomerQueries.cs`; booking, pricing and invoicing call into it |
| Background work | Notification dispatcher, delay checker and expired-record cleanup (`IHostedService`) in the API |

## Not used, on purpose

- **MediatR / CQRS pipeline.** Use cases are plain services called from endpoints; the spec allows "or equivalent CQRS handlers where justified", and the extra indirection was not justified at this size.
- **Redis.** Caches and rate limits are in memory, per instance. One instance is the supported deployment today.

## Deployment shape

Three container images from one `Dockerfile` (`api`, `web`, `migrator`). The migrator applies EF Core migrations with a schema-change login; the apps run with a data-only login (`database/11-least-privilege-logins.sql`). See `docs/Deployment/README.md`.
