# Manager Shipment Workspace UI Fix

## Root cause
The stylesheet was referenced with a relative URL (`app.css`). When the browser opened `/admin/shipments`, it resolved that URL as `/admin/app.css`, which does not exist. The page therefore rendered with browser-default styling.

## Changes
- Added `<base href="/" />` to the document head.
- Changed the stylesheet reference to the root-relative `/app.css`.
- Kept the manager login redirect to `/admin/shipments`.
- Kept the authenticated operations layout separate from the public website layout.

No database schema or shipment workflow changes are included.
