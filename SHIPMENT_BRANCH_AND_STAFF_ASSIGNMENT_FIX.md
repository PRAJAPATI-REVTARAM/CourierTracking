# Shipment branch and staff assignment fix

## What changed
- Admin can change a shipment branch directly from the shipment management page.
- Branch choices are loaded through the Refit API client.
- After branch assignment, the page reloads eligible active pickup staff and delivery agents from that branch.
- Branch change is allowed only while the shipment is still Booked.
- Changing branch clears any pending pickup/delivery staff assignment so staff from the old branch cannot remain attached.
- Branch changes are Admin-only; BranchManager can assign staff within their own branch.
- Assignment is blocked when a shipment has no branch.

## API
`PUT /api/v1/shipments/{id}/branch` with `{ "branchId": "<guid-or-null>" }`.
The endpoint validates an active branch and uses SQL Server rowversion concurrency handling.

## Notes
Run the existing database migrations/scripts from the project before using this change. No schema change is required.


### Follow-up compile fix: encapsulated BranchId

`Shipment.BranchId` has a private setter by design. The API now calls the domain method `Shipment.ChangeBranch(Guid?)` instead of assigning the property directly. The method enforces that branch changes are only allowed while the shipment is still Booked. The API continues to validate that a selected branch is active and clears previous branch staff assignments after a valid branch change.

## Branch update permission and visibility correction

- Admins can change a booked shipment to any active branch or leave it unassigned.
- Branch Managers can see unassigned booked shipments in their shipment list and assign them only to their own active branch. They cannot transfer shipments out of another branch or unassign shipments.
- The branch list returned to a Branch Manager is scoped to that manager's own branch.
- Branch changes remain blocked after pickup / operational handover. The Manage Shipment page disables the update action when the shipment is no longer in `Booked` status and displays API validation errors.
- A branch change clears any pre-existing pickup staff, delivery agent, and pickup schedule so staff from the previous branch cannot remain assigned.
