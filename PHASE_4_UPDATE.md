# Phase 4 — Pickup, Dispatch, Delivery & Proof of Delivery

## Included
- Branch-scoped pickup staff and delivery-agent assignment on shipment management.
- Pickup scheduling and pickup completion scan.
- Dispatch scan and out-for-delivery scan.
- Failed-delivery and retry workflow using the existing shipment state machine.
- Proof of Delivery record with recipient, notes, timestamp, and optional private-storage key.
- Delivered status is now recorded through the POD operation; the Phase 4 screen does not offer a direct manual Delivered status change.
- Delivery agents see only shipments assigned to them; pickup staff see only shipments assigned to them. Branch managers/admins can manage their permitted scope.
- Development-only sample branches, identities and shipment records.

## Fresh database
Run the Web project with `ASPNETCORE_ENVIRONMENT=Development`. `EnsureCreatedAsync` creates the complete current schema and development seed records.

## Existing Phase 3 database
1. Back up `CourierTrackingDb`.
2. Run `database/phase-4-operations-upgrade.sql` in SQL Server Management Studio.
3. Start the Web project in Development. The startup seed adds demo branches/users/shipments without resetting existing records.

`EnsureCreated` does not update an existing database. Do not rely on it to create Phase 4 tables on a Phase 3 database.

## Development demo accounts
All are created only in Development and are local demo credentials. Change them immediately before any shared or production use.

| Role | Login | Password |
|---|---|---|
| Admin | `admin@courier.local` | `Admin@12345!` |
| Branch Manager | `manager.ggn@courier.local` | `Manager@12345!` |
| Pickup Staff | `staff.ggn@courier.local` | `Staff@12345!` |
| Delivery Agent | `agent.ggn@courier.local` | `Agent@12345!` |
| Churu Staff | `staff.churu@courier.local` | `Staff@12345!` |

The environment variables `COURIER_ADMIN_EMAIL` and `COURIER_ADMIN_PASSWORD` can additionally create/promote a custom development administrator.

## Demo data
- Gurugram Head Office (`GGN-HQ`) and Churu Branch (`CHU-01`).
- Five sample shipments across Booked, InTransit, OutForDelivery, Delivered and Booked states, including one sample POD.
- Sample pickup and delivery-agent assignments for Gurugram shipments.

Sample tracking numbers: `CRX{current-year}000001` through `CRX{current-year}000005` (the actual year is generated at first startup).

## POD storage note
The database stores only a `ProofStorageKey`, not uploaded image bytes. Integrate private Azure Blob/S3/local protected storage and an authenticated upload endpoint before collecting actual signatures or photos. Never store public upload URLs or raw sensitive documents in this field.

## Validation status
Source and SQL script were reviewed for consistency, but this environment does not have the .NET 10 SDK or SQL Server. Build, EF schema creation, and SQL execution have not been run here. Please run `dotnet restore` and `dotnet build` on a .NET 10 machine after applying the SQL upgrade when using an existing database.
