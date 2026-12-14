# Confirm Pickup concurrency fix (.NET 10)

## What changed

- `ShipmentWriter.RecordPickupAsync` now creates a fresh `AppDbContext` using `IDbContextFactory<AppDbContext>` for the pickup command.
- It starts a SQL Server `SERIALIZABLE` transaction and reads the shipment with `UPDLOCK, ROWLOCK`, serializing simultaneous Confirm Pickup requests.
- Shipment status, tracking event, and `PickedUpUtc` are saved in one transaction.
- A repeated request after pickup is idempotent: it does not add a duplicate tracking event.
- The pickup API maps missing shipments to HTTP 404 and invalid/current-state/concurrency conflicts to HTTP 409 with a readable message.

## Database requirement

The `dbo.Shipments.RowVersion` column must be SQL Server `rowversion`/`timestamp`, as configured by EF Core with `IsRowVersion()`. If the database has not received this column, back up the database and run `database/05-shipment-rowversion-concurrency-fix.sql` once. Do not run it if `RowVersion` already exists as a correctly configured SQL Server rowversion column.

## Files changed

- `src/CourierTracking.Infrastructure/Services.cs`
- `src/CourierTracking.Api/Program.cs`

No schema migration is required for the code change itself.
