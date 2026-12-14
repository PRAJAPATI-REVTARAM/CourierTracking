# Dispatch concurrency fix

## Cause

The application uses a scoped EF Core `AppDbContext` in a Blazor Server circuit. A circuit can remain alive for a long time, and EF Core's change tracker can retain a previously loaded `Shipment` (including an old SQL Server `RowVersion`). A later LINQ query can return that tracked instance without replacing its original concurrency value. The subsequent update then affects zero rows and throws `DbUpdateConcurrencyException`.

## Changes

- Clear the context change tracker at the start of shipment mutation commands so each operation loads current shipment and assignment data.
- `RecordDispatchAsync` now accepts only `PickedUp` shipments and is idempotent for shipments already in `InTransit`.
- Shipment status, dispatch tracking event, and assignment dispatch timestamp are saved in one `SaveChangesAsync` operation.
- On a genuine concurrent update, the writer clears tracked state and checks the committed status. If another request already dispatched the shipment, the operation is treated as successful; otherwise a clear conflict message includes the latest status.
- No database schema changes are introduced. The previously supplied `05-shipment-rowversion-concurrency-fix.sql` remains required for databases that do not yet have `dbo.Shipments.RowVersion`.

## Validation

Source changes and archive integrity were checked. A .NET build and SQL Server runtime test were not run in this environment.
