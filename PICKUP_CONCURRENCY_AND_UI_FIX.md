# Pickup concurrency and operational UI fix

## Changes
- Clear stale EF Core tracked entities at the start of each shipment operation in the interactive Blazor page. The scoped DbContext can live for the lifetime of a Blazor circuit, so previously loaded Shipment instances can otherwise carry an old SQL Server rowversion.
- Make pickup recording resilient to a real concurrent update: after a rowversion conflict, discard tracked state, reload the shipment and assignment, treat an already-completed pickup as idempotent success, or retry once if the shipment is still Booked. Other statuses return a clear business message.
- Align the Country/State/City labels and required marker in the location selector.
- Make the tracking-note field span the full operational form width for a more balanced layout.

## Database
No schema changes. Keep the previously applied `05-shipment-rowversion-concurrency-fix.sql` if using SQL Server rowversion concurrency.

## Validation
ZIP integrity and source-level checks performed. .NET build, SQL Server execution, and browser visual testing were not available in this environment.
