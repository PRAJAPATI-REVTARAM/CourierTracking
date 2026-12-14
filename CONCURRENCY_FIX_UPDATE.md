# Shipment optimistic concurrency fix

## Root cause addressed
The EF Core model maps `Shipment.RowVersion` as a SQL Server `rowversion` concurrency token. Existing databases created before that mapping may not have the matching physical column, because `EnsureCreated()` does not upgrade an existing schema. A mismatch can cause updates to affect zero rows and EF Core to throw `DbUpdateConcurrencyException`.

## Changes
- Added `database/05-shipment-rowversion-concurrency-fix.sql` to add the SQL Server-generated `RowVersion` column when it is missing. It stops safely if a same-named column exists with an incompatible type.
- Dispatch and Out-for-Delivery now update shipment status, tracking event, and assignment timestamp in one `SaveChangesAsync` operation instead of saving the shipment and assignment separately.
- The shipment operations page catches `DbUpdateConcurrencyException`, clears stale tracked entities, reloads current database state, and displays a clear conflict message instead of a generic failure.

## Required deployment step
1. Back up the database.
2. Run `database/05-shipment-rowversion-concurrency-fix.sql` in SQL Server Management Studio against the CourierTracking database.
3. Deploy this project and restart the app.

The script is idempotent when the column is already correctly configured. It does not delete or rewrite shipment records.

## Validation
Source changes and SQL script were reviewed. ZIP integrity can be checked after packaging. A .NET build and SQL Server execution are not claimed unless run in an environment with the .NET SDK and SQL Server.
