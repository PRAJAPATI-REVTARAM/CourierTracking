# Deployment

Two apps share one SQL Server database: **CourierTracking.Web** (staff portal and public site) and **CourierTracking.Api**. The Web app must reach the API at `Api:BaseUrl`.

## 1. Configuration

Set these per environment, from environment variables or a secret store (never commit secrets). Environment-variable names use `__` for `:`.

| Setting | App | Notes |
|---|---|---|
| `ConnectionStrings__CourierDb` | both | SQL Server connection string. Use a login with only the rights the app needs (see section 5) |
| `Jwt__SigningKey` | both | Same value in both, at least 32 bytes, random. The development key is refused outside Development |
| `Jwt__Issuer`, `Jwt__Audience` | both | Defaults `CourierTracking.Web` / `CourierTracking.Api`; must match in both |
| `Api__BaseUrl` | Web | HTTPS address of the API |
| `ReverseProxy__KnownProxies__0` … | both | IP addresses of your reverse proxy / load balancer, so rate limits see the visitor IP |
| `COURIER_ADMIN_EMAIL`, `COURIER_ADMIN_PASSWORD` | Web | First administrator, created on start if missing; never changed afterwards. Remove after first sign-in |
| `FileStorage__RootPath` | API | Private folder for proof-of-delivery files, outside any web root; back it up |
| `TrackingNumber__Prefix`, `TrackingNumber__SequenceDigits` | API | Default `CRX` and 6 (CRX2026000001) |
| `Notifications__Email__*`, `Notifications__Sms__*` | API | Providers are off by default; see `PHASE_7_BILLING_NOTIFICATIONS.md` |
| `Serilog__MinimumLevel__Default` etc. | both | Log levels (`Serilog` section). The console output format is set by `Logging__Json` |
| `Database__ApplyMigrationsOnStartup` | Web | `false` by default outside Development. Leave it off and migrate explicitly |
| `Security__RequireMfaForRoles__0` … | both | Roles that must use two-step verification, e.g. `Admin`; set the same list in both apps. Empty: optional for everyone |
| `Security__ContentSecurityPolicy` | Web | Replaces the default Content-Security-Policy (only if you add a CDN or similar) |
| `DataProtection__CertificatePath`, `DataProtection__CertificatePassword` | both | A .pfx that encrypts the Data Protection keys stored in SQL. Give **both** apps the same certificate. Startup stops if it cannot be loaded |
| `RateLimits__AuthenticatedRequestsPerMinute` | API | Per signed-in account, default 1200 |
| `Logging__Json` | both | `true`: compact JSON console logs with trace ids (on in the container images) |
| `OTEL_EXPORTER_OTLP_ENDPOINT` (and the other standard `OTEL_*` variables) | both | Turns on OpenTelemetry traces and metrics export. Or `OpenTelemetry__OtlpEndpoint` with `OpenTelemetry__Protocol` (`grpc` or `http/protobuf`) |

## 2. Database

Install the pinned EF Core tool once in the repository: `dotnet tool restore`.

### New database
```bash
export ConnectionStrings__CourierDb='Server=…;Database=CourierTrackingDb;…'
dotnet ef database update --project src/CourierTracking.Infrastructure
```
Or produce a reviewed script for a DBA. The script checks the history table, so it can be run again safely:
```bash
dotnet ef migrations script --idempotent --project src/CourierTracking.Infrastructure -o migrate.sql
sqlcmd -S <server> -d CourierTrackingDb -I -i migrate.sql
```
`-I` (quoted identifiers on) is required with `sqlcmd`, because the schema has filtered indexes. SSMS has it on by default.

### Existing database from an earlier release
1. Back up the database and stop both apps.
2. Run any upgrade scripts in `database/` that it has not had, in order (04 → 09). Each is safe to run twice.
3. Run `database/10-adopt-ef-migrations.sql` once. It records the first migration as applied; it refuses to run on a database older than Phase 7.
4. Run `dotnet ef database update` (or the idempotent script) to apply later migrations.

### Every start
The Web app checks the schema. If a migration is pending it logs what to run and exits with code 1, without changing anything. It then adds missing roles, location masters, billing settings and message templates, and creates the first administrator if the variables are set.

### Migration bundle
A single executable that applies pending migrations, useful where the .NET SDK is not installed:
```bash
dotnet ef migrations bundle --project src/CourierTracking.Infrastructure --configuration Release -o efbundle
./efbundle --connection "Server=…;Database=CourierTrackingDb;User Id=courier_migrator;Password=…;Encrypt=True"
```
The `migrator` container image contains this bundle.

## 3. Publish and run
```bash
dotnet publish src/CourierTracking.Api -c Release -o out/api
dotnet publish src/CourierTracking.Web -c Release -o out/web
```
Run each behind HTTPS (IIS, Kestrel behind nginx, or containers). Both send HSTS outside Development. Start the API first.

### Containers
```bash
docker build --target api      -t courier-tracking/api .
docker build --target web      -t courier-tracking/web .
docker build --target migrator -t courier-tracking/migrator .
```
Images run as the non-root `app` user (UID 1654), listen on port 8080 over HTTP, write JSON logs, and contain no `appsettings.Development.json`. The API keeps proof-of-delivery files under `/app/data/private-files`: mount a volume at `/app/data` and back it up.

`deploy/compose.yaml` runs the whole stack on one host: SQL Server, database and login creation (`database/11-least-privilege-logins.sql`), migrations with the migrator login, grants again, then the API and Web.
```bash
cp deploy/.env.example deploy/.env    # fill in every value; never commit this file
docker compose --env-file deploy/.env -f deploy/compose.yaml build
docker compose --env-file deploy/.env -f deploy/compose.yaml up -d
```
The Web app is published on `WEB_PORT` (default 8080) over HTTP, which is enough to try it on the same machine at `http://localhost:<port>`. For anyone else, put a TLS reverse proxy in front of it and set `ReverseProxy__KnownProxies`. To upgrade, rebuild and run `up -d` again; the migrate and grant steps run before the apps start. To use an existing SQL Server instead, run the migrator image and script 11 against it and start only `api` and `web`.

### Reverse proxy
- Terminate TLS at the proxy and forward `X-Forwarded-For` (both apps) and `X-Forwarded-Proto` (Web). List the proxy's IP addresses in `ReverseProxy__KnownProxies` in both apps; otherwise every visitor shares one rate limit and the Web app does not know the request was HTTPS.
- Staff sign-in needs HTTPS: the sign-in cookie is always marked `Secure`, so over plain HTTP browsers accept it only on `localhost`.
- Pass WebSocket upgrades through for `/_blazor` (Web) and `/hubs/tracking` (API), with an idle timeout of at least 60 seconds.
- The apps redirect HTTP to HTTPS only when they know the HTTPS port. Behind a proxy that already redirects, this is harmless; if the logs warn "Failed to determine the https port for redirect", set `ASPNETCORE_HTTPS_PORTS` or let the proxy do the redirect.

## 4. Health checks

| URL | Meaning |
|---|---|
| `/health/live` | The process is running (no dependencies checked); use for liveness / restart decisions |
| `/health/ready` | The database answers (API: and the proof-of-delivery folder is writable); use for readiness / load-balancer membership |
| `/health` | Same as `/health/live`, kept for older monitors |

Responses are `Healthy` / `Unhealthy` with no internal details.

## 5. Least-privilege database access

`database/11-least-privilege-logins.sql` creates two logins and is safe to run again (run it after each migration):

| Login | Rights | Used by |
|---|---|---|
| `courier_migrator` | `db_ddladmin`, read, write | migrations only |
| `courier_app` | read, insert, update, delete on `dbo`; **cannot** change the schema, update or delete `AuditLogs`, or touch `__EFMigrationsHistory` | API and Web |

```bash
sqlcmd -S <server> -U sa -C -I -i database/11-least-privilege-logins.sql \
  -v DatabaseName="CourierTrackingDb" AppLogin="courier_app" AppPassword="<from your secret store>" \
     MigratorLogin="courier_migrator" MigratorPassword="<another secret>"
```
Passwords must not contain a single quote. With the app login the apps cannot change the schema, so leave `Database__ApplyMigrationsOnStartup` off.

### Phase 8 upgrade
Phase 8 adds one migration (`AddUserThemePreference`: a nullable `ThemePreference varchar(10)` column on `AspNetUsers`). It is additive and safe to apply with the apps running, but the new Web version refuses to start until it is applied. Apply it with `dotnet ef database update` or the idempotent script above.

The Web app now sends `Accept-CH: Sec-CH-Prefers-Color-Scheme` so browsers that support it can say whether the device is in dark mode. A reverse proxy must pass that request header through (most do by default) for the "System" theme to render correctly on the first response; otherwise the page corrects itself after it loads.

### Phase 9 upgrade
Three additive migrations: `Phase9AuditAndDataProtection` (`AuditLogs`, `DataProtectionKeys`), `Phase9Idempotency` (`IdempotencyRecords`) and `Phase9PerformanceIndexes` (index changes on `Shipments` and `TrackingEvents`). Apply them before starting the new version. Index builds lock `Shipments` briefly on Standard and Express editions (under 5 seconds at 200,000 shipments); on a very large table run them in a quiet period. Everyone is signed out once, because the sign-in keys move into the database. See `PHASE_9_PRODUCTION_HARDENING.md`.

## 6. Limits of the current version
- **One instance of each app.** Rate limits, the tracking cache and SignalR connections are in memory, and proof-of-delivery files are on local disk. Scaling out needs shared storage, a SignalR backplane and shared rate-limit counters. (Data Protection keys and idempotency records are already shared through SQL.)
- **Not tested:** Windows/IIS hosting, Azure SQL, and SQL Server with Windows authentication. Everything was verified on Linux with SQL Server 2022 in Docker.
