# Pickup duplicate-transition fix

## Problem
A repeated Confirm pickup request could try to advance a shipment that was already `PickedUp`, producing `Invalid transition PickedUp -> PickedUp`.

## Changes
- `ShipmentWriter.RecordPickupAsync` now loads the shipment and pickup assignment, then persists the status, tracking event, and pickup timestamp together.
- Repeated pickup requests are idempotent: when the shipment is already `PickedUp`, no duplicate tracking event is created. A missing pickup timestamp is repaired.
- Pickup confirmation is rejected with a clear message for any status other than `Booked` or `PickedUp`.
- The shipment operations page prevents duplicate clicks while an action is saving and reloads persisted shipment state after errors.

No database schema change is required.
