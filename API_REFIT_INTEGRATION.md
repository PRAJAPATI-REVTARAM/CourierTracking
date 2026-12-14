# CourierTracking API + Refit integration (.NET 10)

## Architecture

`CourierTracking.Web` is now an API consumer for operational data. Blazor components use the typed `ICourierApi` Refit client; they do not inject `AppDbContext`, `ShipmentWriter`, `UserManager`, or `RoleManager` for business operations.

`CourierTracking.Api` owns operational HTTP endpoints, authorization, validation boundaries, and SQL Server access. `CourierTracking.Contracts` contains API request/response DTOs and the Refit interface. The existing Domain/Application/Infrastructure projects remain the business and persistence layers.

## Run locally

Run both hosts. The checked-in launch profiles use:

- Web: `https://localhost:7281` / `http://localhost:5281`
- API: `https://localhost:7282` / `http://localhost:5282`

`CourierTracking.Web/appsettings.json` points `Api:BaseUrl` to `https://localhost:7282`.

Both applications must use the same SQL Server connection string and the same JWT settings. For local Development the checked-in key is a development-only placeholder. Before any shared/test/production deployment, set the same strong secret in both processes using `Jwt__SigningKey`; also set `Jwt__Issuer=CourierTracking.Web` and `Jwt__Audience=CourierTracking.Api`. Configure `Api__BaseUrl` in Web for the deployed API URL. Do not expose the signing key to browser JavaScript or commit a production key.

Start the API project first, then the Web project. OpenAPI is exposed by the API in Development at `/openapi/v1.json`.

## Authentication flow

The Web login validates credentials with ASP.NET Identity and places a signed, eight-hour API JWT in the protected server-side authentication cookie as an additional claim. The scoped Refit `AuthorizationHeaderValueGetter` reads that claim from the current Blazor circuit authentication state and supplies the `Authorization: Bearer` header. The Refit client and its `HttpClient` are scoped to the circuit; this avoids capturing circuit-scoped authentication state in an `IHttpClientFactory` pooled handler scope. The API validates JWT signature, issuer, audience and expiry independently. Public tracking is the only unauthenticated business endpoint and is rate-limited; it returns no sender/receiver personal information.

The eight-hour token lifetime currently requires the user to sign in again after expiry. A production deployment with longer sessions should add a refresh-token flow and key rotation.

## API coverage

- Public tracking
- Shipment listing/search/status filter/pagination and details
- Shipment creation and branch assignment
- Pickup, dispatch, out-for-delivery, failed-delivery, retry and POD
- Dashboard metrics, weekly bookings, status counts and recent shipments
- Branch list/create/activate/deactivate
- Country/state/city lookup, city create and activate/deactivate
- Staff list/create and branch-scoped assignment options

Shipment endpoints apply role policies and branch/assignment-level access checks. Assignment and operational writes still run through the existing `ShipmentWriter` service in the API process. Database contexts are scoped to the API request; `AddDbContextFactory` is registered for context-per-operation consumers and to avoid relying on a long-lived Blazor circuit context.

## Notes

- Run the existing database scripts/migrations before deployment; this change does not replace schema upgrades.
- The API and Web must share the same SQL Server database and JWT issuer/audience/signing key.
- HTTPS is required because the Web authentication cookie is Secure and the API bearer token must be protected in transit.
- Validate API URL, TLS certificate trust, JWT secret, and database permissions in each environment.

### Visual Studio startup

In Solution Properties → Startup Project, choose **Multiple startup projects** and set both `CourierTracking.Api` and `CourierTracking.Web` to **Start**. Start the API before navigating through the Web UI. The Web UI calls the API over HTTPS; do not change only one project's JWT settings or SQL connection string.


## Refit 401 Unauthorized troubleshooting (Fix 2)

The Web project now uses `CourierApiAuthorizationHandler` to attach the API token explicitly as `Authorization: Bearer <token>` from the authenticated Blazor circuit. It fails with a clear Web-side message if the user is unauthenticated or the token claim is missing, rather than silently sending an empty token.

After replacing the project, stop both applications, rebuild, clear the old site authentication cookie (or use a private browser window), and sign in again. Confirm that `Jwt:SigningKey`, `Jwt:Issuer`, and `Jwt:Audience` match in both `CourierTracking.Web/appsettings.json` and `CourierTracking.Api/appsettings.json`, and that `Api:BaseUrl` points to the API HTTPS port (default `https://localhost:7282`). The API now logs JWT validation failures without logging the bearer token.
