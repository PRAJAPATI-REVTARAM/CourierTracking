# Phase 2 — Shipment operations UI

## Added
- `/admin/shipments`: authenticated shipment list.
- Server-side search across tracking number, sender, receiver, origin and destination.
- Server-side status filtering and pagination (10/25/50 rows).
- Links from each row to shipment management and public tracking.
- Dashboard and main navigation links to the shipment list.
- Responsive filter and pagination styles.

## Existing operational flow retained
- Admin sign-in and role-protected admin pages.
- Shipment creation with transactional annual tracking sequence.
- Domain status transition validation and shipment event history.
- Public tracking by tracking number.

## Run
```powershell
dotnet restore
dotnet build
dotnet run --project src/CourierTracking.Web
```

## Important scope note
This is an incremental phase, not the complete enterprise specification. Branch isolation, staff and delivery-agent roles, proof of delivery, billing, notification outbox, SignalR, API JWT, advanced reporting, and automated test projects remain future phases. Build/test verification must be performed with the .NET 10 SDK and SQL Server in the target environment.
