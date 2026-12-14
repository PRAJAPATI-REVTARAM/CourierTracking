# Phase 3 — Branch, Hub & Staff Management

## Delivered
- Branch/Hub administration: create branch, unique branch code, city/address, activate/deactivate.
- Staff account creation using ASP.NET Core Identity, password policy, email uniqueness and role assignment.
- Operational roles: `Admin`, `BranchManager`, `Staff`, `DeliveryAgent`.
- Staff are assigned to one branch at account creation.
- Shipments created by non-admin staff are automatically assigned to their branch.
- Shipment list and shipment detail/update paths enforce branch scope on the server; inactive or unassigned branches cannot access scoped shipments.
- Admin retains organization-wide visibility. Public tracking remains independent of staff access.

## Routes
- `/admin/branches` — Admin only.
- `/admin/staff` — Admin only.
- `/admin/shipments` — Admin, BranchManager, Staff, DeliveryAgent (branch-scoped except Admin).
- `/admin/new` — Admin, BranchManager, Staff.
- `/admin/shipment/{id}` — Admin, BranchManager, Staff, DeliveryAgent (branch-scoped except Admin).

## Existing database upgrade
The starter uses `EnsureCreated` for development bootstrap. `EnsureCreated` does not evolve an existing database. Back up the database and run `database/phase-3-branch-staff-upgrade.sql` against `CourierTrackingDb` before starting this version against the existing database. New empty development databases are created from the updated EF model.

## Important production hardening still required
- Replace development `EnsureCreated` bootstrap with reviewed EF Core migrations and a deployment migration step.
- Add invitation/reset-password flows rather than distributing temporary passwords manually.
- Add branch assignment/change audit history, user deactivation UI, fine-grained permissions, and integration tests.
- The current admin/staff forms are server-rendered Blazor pages; deploy behind HTTPS and retain the configured secure cookies/antiforgery protections.

## Validation
The archive is structurally checked. This environment does not have the .NET SDK, so `dotnet restore`, `dotnet build`, and runtime/database tests could not be executed here.
