# Phase 6 — Delivery Operations (master specification §4, §7, §8, §9; Phase 6)

Covers pickup, dispatch between branches and hubs, delivery with proof, exceptions and returns. Builds on Phase 5 (Admin & Staff Portal) without changing its URLs or roles.

## 1. Requirement understanding

| Spec item | What was built |
|---|---|
| Pickup request, scheduling, agent, status, confirmation, failure reasons | Pickup queue with bulk scheduling (agent + time); confirm pickup; failed pickup with a fixed reason list and note; numbered pickup attempts |
| Branch transfer, receive, dispatch, inbound/outbound | Dispatch manifests (`MF-yyyyMMdd-NNN`) from one branch or hub to another: load by scan, dispatch, receive by scan, close (with shortage handling), cancel; custody moves on receipt |
| Delivery assignment, manifest (run sheet), out for delivery | Delivery desk: send several shipments out with an agent in one step; printable run sheet per agent and day |
| Delivery attempts, failure reason, reschedule | Numbered delivery attempts (one open at a time), failure reasons, optional "recipient asked for" date, retry up to `Delivery:MaxDeliveryAttempts` |
| OTP verification (configurable) | `Delivery:OtpMode` = `Disabled`, `CodOnly` or `All`; 6-digit code stored as a PBKDF2 hash, expiry, wrong-guess limit, resend throttling |
| Signature, photo, proof of delivery | Signature pad (finger/stylus) and up to 3 photos; files validated, re-encoded without metadata and stored outside `wwwroot`; served only to authorised staff |
| Return to origin | Return initiated (reason), travels back on a manifest, handed over to the sender at the booking branch |
| Exception statuses | On hold, Address issue, Damaged, Lost (raise / change / resolve); Pickup failed, Delivery attempted (failed), Returned to origin |
| Hub statuses | Received at origin hub; Arrived at destination (receipt at a non-hub branch); hub receipts keep the shipment in transit |

## 2. Architecture and design decisions

- **Custody.** `Shipments.HandlingBranchId` is the branch physically holding the shipment; `BranchId` stays the booking branch. Every operation is authorised against custody, so the Jaipur hub can work a Gurugram booking once it has scanned it in, and Gurugram can no longer change it.
- **Manifests move custody, not status changes.** Loading needs the origin's custody. Dispatch puts every item in transit. Each receipt scan moves that shipment to the destination. Receipt at a hub records a scan and keeps the shipment in transit; receipt at a branch or head office marks it *Arrived at destination*. A manifest closes itself when every item is received. Closing early asks for confirmation and marks the rest as *Lost* (an open exception), which the public page shows as "Under investigation".
- **Attempts are rows, not just statuses.** `PickupAttempts` and `DeliveryAttempts` keep who, when, outcome, reason and note. A filtered unique index allows only one open delivery attempt per shipment. Shipments already out for delivery before the upgrade get an attempt row when their first outcome is recorded.
- **Exceptions (holds) remember where they came from.** `HeldFromStatus` stores the status to return to; resolving restores it. Reasons stay internal; the public page shows neutral wording.
- **Proof files are two-step.** An upload creates a *staged* file. Confirming delivery attaches the staged files to the proof. A background service deletes staged files older than `StagedFileRetentionHours`. Attached files are never deleted.
- **Wrong delivery codes are counted even though the request fails.** The failed-check count is committed before the error is returned, so retrying cannot get around the limit.
- **History stays immutable.** Every step appends a tracking event with who recorded it and at which branch. Nothing is edited or deleted.
- **Web pages call the API only** (Refit), as in Phase 5. Proof images are fetched by the Web server with the user's API token (`/portal/pod-files/...`), so the browser never needs the token or a public file URL.

## 3. Database

New tables: `PickupAttempts`, `DeliveryAttempts`, `DispatchManifests`, `DispatchManifestItems`, `ProofOfDeliveryFiles`, `DocumentSequences` (manifest numbers).

New columns:
- `Shipments`: `HandlingBranchId` (FK, set to the booking branch on upgrade), `HeldFromStatus`, `ReturnReason`, `ReturnInitiatedUtc`, `ReturnedUtc`, `ReturnReceivedBy`.
- `TrackingEvents`: `RecordedByUserId`, `BranchId`.
- `ProofsOfDelivery`: `Relationship`, `OtpVerified`, `CodCollected decimal(18,2)`.

Key constraints:
- One open delivery attempt per shipment: `UX_DeliveryAttempts_OpenPerShipment`, filtered on `Outcome = 'Pending'`.
- One loaded manifest item per shipment: `UX_DispatchManifestItems_LoadedShipment`, filtered on `Status = 'Loaded'`.
- Unique manifest number and unique storage key.

Queue indexes: `(HandlingBranchId, Status)` and `(AgentUserId, StartedUtc)`.

**Upgrade script:** `database/08-phase6-delivery-operations.sql`. Run it after `07-phase5-operations-portal.sql`.
- Back up the database and stop both apps first.
- The script runs in one transaction, and running it twice is safe.
- I tested it on a copy of a Phase 5 database: it ran twice without errors, and the resulting schema matched a newly created database exactly.
- New Development databases are created with all of this automatically.

## 4. Files

**Domain**
- `Operations.cs`: enums, `PickupAttempt`, `DeliveryAttempt` (code issue and check), `DispatchManifest`.
- `Shipment.cs` and `ShipmentDetails.cs`: lifecycle, custody, holds and returns.

**Application**
- `DeliveryOptions`, `IFileStorage`, `ImageSanitizer` (JPEG/PNG validation and metadata stripping), `ForbiddenOperationException`.

**Infrastructure**
- `Delivery/`: `ShipmentOperations`, `ManifestService`, `DeliveryOperationsRegistration` (with the staged-file cleanup service), `LoggingDeliveryOtpSender` (Development only).
- `FileStorage/LocalFileStorage`.
- `Queries/DeliveryQueries`.
- Mappings in `AppDbContext`.

**API**
- `Endpoints/DeliveryEndpoints.cs` (queues, runs, manifests, proof files) and new operations in `ShipmentEndpoints.cs`.
- New policies in `ApiPolicies`.
- 403 mapping in `ApiExceptionHandler`.

**Web**
- New pages:
  - `Pages/Admin/Pickups.razor`
  - `Deliveries.razor`
  - `RunSheet.razor`
  - `Manifests.razor`
  - `ManifestDetails.razor`
  - `ManifestPrint.razor`
- Rewritten: `ManageShipment.razor`, which now has next-step actions, attempts, custody, proof capture and display, and exception and return dialogs.
- New services: `Services/PodFileProxy.cs` and the `ctPortal.signature` pad in `wwwroot/js/portal.js`.
- Updated:
  - Navigation in `MainLayout.razor`.
  - Dashboard KPIs: open exceptions and returns in progress.
  - Public tracking: a "Running late" note.
  - `PortalText`.
  - `portal.css`.

**Database:** `database/08-phase6-delivery-operations.sql`.

**Tests**
- Unit: `DeliveryOperationsTests`, `OtpAndManifestTests`, `ImageSanitizerTests`, plus Phase 6 additions to the public tracking tests.
- Integration: `DeliveryOperationsApiTests` (with an OTP fixture) and `LocalFileStorageTests`.

## 5. NuGet packages

Added: `Microsoft.Extensions.Hosting.Abstractions` 10.0.16 to Infrastructure, for the background cleanup service.

No other new packages. Image checking and re-encoding use no third-party imaging library: the sanitizer parses JPEG segments and PNG chunks itself, and drops everything except image data.

## 6. Configuration (API `appsettings.json`)

```json
"Delivery": {
  "MaxDeliveryAttempts": 3,
  "RequireSignature": false,
  "RequirePhoto": false,
  "OtpMode": "Disabled",          // Disabled | CodOnly | All
  "OtpValidityHours": 24,
  "OtpMaxChecks": 5,
  "MaxPhotosPerDelivery": 3,
  "MaxPhotoBytes": 5242880,
  "MaxSignatureBytes": 524288,
  "StagedFileRetentionHours": 24
},
"FileStorage": { "RootPath": "App_Data/private-files" }
```

- **`FileStorage:RootPath`**
  - A relative path resolves from the API's content root.
  - The app refuses to start if the folder is inside a `wwwroot`.
  - In production, point it at a persistent folder that only the API's service account can read and write.
  - Include that folder in backups, because proof files are not stored in the database.
- **`Delivery:OtpMode`**
  - Only a development sender exists today. It writes the code to the API log, marked "DEVELOPMENT ONLY".
  - Outside Development, the API refuses to start if `OtpMode` is not `Disabled` and no real SMS or email sender is registered. Real senders arrive in Phase 7.

## 7. API (all under `/api/v1`, JWT required)

| Method and path | Policy | Purpose |
|---|---|---|
| `GET /operations/queue?queue=&search=&branchId=` | staff | Pickup and delivery desk queues: `pickup`, `ready`, `out`, `failed`, `exceptions`, `returns`, with counts |
| `POST /operations/pickups/schedule` | AssignmentManage | Schedule pickups for several shipments: one agent, one time |
| `POST /operations/deliveries/start-run` | AssignmentManage | Send several shipments out with one agent |
| `GET /operations/run-sheet?agentId=&date=` | staff (agents: own sheet only) | One agent's stops for a day |
| `POST /shipments/{id}/pickup`, `/pickup-failed` | PickupRecord | Confirm pickup (safe to repeat), or record a failed visit |
| `POST /shipments/{id}/receive`, `/dispatch` | HubOperations / DispatchRecord | Receive at the origin hub; dispatch for delivery by the same branch |
| `POST /shipments/{id}/out-for-delivery`, `/retry-delivery`, `/failed-delivery` | DeliveryManage | Delivery attempts |
| `POST /shipments/{id}/otp/resend` | DeliveryManage | Send a new delivery code (throttled) |
| `POST /shipments/{id}/pod` | PodRecord | Confirm delivery with recipient, code, signature, photo IDs and COD amount |
| `POST /shipments/{id}/pod-files` (multipart: `kind`, `file`); `GET`/`DELETE /shipments/{id}/pod-files/{fileId}` | PodRecord | Upload, download or remove proof files. Downloads are served as `private, no-store`, `nosniff` |
| `POST /shipments/{id}/hold`, `/resume` | HubOperations | Raise, change or resolve an exception |
| `POST /shipments/{id}/return`, `/return-complete` | HubOperations | Start a return; hand the shipment back to the sender |
| `GET /manifests`, `GET /manifests/{id}`, `GET /manifests/{id}/candidates`, `GET /manifests/destinations` | HubOperations | List manifests, view one, list shipments that can be loaded, list destination branches |
| `POST /manifests`; `/{id}/items` (load by scan); `DELETE /{id}/items/{shipmentId}`; `/{id}/dispatch`; `/{id}/receive`; `/{id}/close`; `/{id}/cancel` | HubOperations | Manifest steps |

Error responses use ProblemDetails:
- 400 for validation errors.
- 403 when the shipment is not in your custody, or is not assigned to you.
- 404 when you cannot see it.
- 409 for a business rule (for example "Assign pickup staff before recording pickup", "This shipment is not on this manifest", a wrong delivery code with the attempts left, or attempts exhausted).

The previous failed-delivery request body is still accepted, so older clients keep working.

## 8. Blazor UI

**Navigation by role**
- Pickup management, or "My pickups": admins, managers and staff.
- Delivery management, or "My deliveries": admins, managers and agents.
- Dispatch manifests: admins and managers.

**Pickup management**
- Lists bookings waiting for collection. Select several, choose an agent and a time, and schedule them together.
- Admins choose a branch first.

**Delivery desk (managers)**
- Tabs for Ready, Out for delivery, Failed attempts, Exceptions and Returns, each with a count.
- Select ready shipments and send them out with an agent.
- Links to each agent's printable run sheet.

**My deliveries (agents)**
- Today's stops as cards, with COD amounts to collect.

**Shipment page**
- A "Next step" panel shows only the actions that the role, the custody and the status allow. It explains when something is blocked, or when the shipment is on a manifest.
- Optional scan city and note: if left blank, the city of the branch holding the shipment is used.
- The proof-of-delivery panel has:
  - recipient name and relationship
  - a COD "collected in full" checkbox
  - the delivery code, with resend
  - a signature pad
  - photo upload (camera on phones)
  - notes
  - "Could not deliver"
- Recorded proof shows the signature and photos through the private proxy.
- Also shows the attempts table, full history (who and which branch), custody and manifests.

**Manifests**
- List with direction and status filters, and a New manifest dialog.
- Detail page with a scan box for loading or receiving, which works with handheld scanners that press Enter.
- A loadable-shipments list, the items table, and dispatch, cancel and close dialogs. Closing with missing items needs an explicit confirmation.
- A printable A4 manifest.

**Also**
- Dark mode, and phone layouts checked at 390 px wide.
- Public tracking adds a "Running late" note and neutral wording for every exception.

## 9. Validation and error handling

- Requests are validated on the server, with FluentValidation where Phase 5 already used it, and with domain guards for state rules.
- Reason codes are fixed lists (enums), and free text has length limits.
- Uploads:
  - Only JPEG and PNG are accepted, checked by content rather than file extension.
  - Size limits come from configuration. Truncated or corrupt files are rejected.
  - EXIF, GPS, comments and trailing data are removed before storage.
  - Signatures must be PNG.
- Files are stored under random keys, and a storage key is never accepted from a user. Paths outside the storage root are refused.
- Unexpected errors in portal actions are now logged on the Web server (`CourierTracking.Web.Portal`), while users see only a friendly message.

## 10. Testing

Run from the solution folder:

```bash
dotnet build CourierTracking.slnx
```

```bash
dotnet test --project tests/CourierTracking.UnitTests
```

```bash
dotnet test --project tests/CourierTracking.ArchitectureTests
```

Integration tests need a SQL Server they can create databases on. Without `COURIER_TEST_SQL` they are skipped, not passed.

```bash
COURIER_TEST_SQL="Server=localhost,1433;User Id=sa;Password=<password>;TrustServerCertificate=True" dotnet test --project tests/CourierTracking.IntegrationTests
```

## 11. Verification performed for this delivery

All checks ran on Linux, against SQL Server 2022 in Docker.

**Build and tests**
- `dotnet build CourierTracking.slnx`: 0 warnings, 0 errors.
- Unit tests: 163 of 163 passed.
- Architecture tests: 5 of 5 passed.
- Integration tests: 43 of 43 passed, with `COURIER_TEST_SQL` set.

**Browser checks (Chromium via Playwright), with both apps running**
- Every role opened every new page. Access rules matched the design: staff and agents get "Access restricted" where intended.
- End-to-end flows clicked through:
  - Bulk pickup scheduling, then confirm pickup by staff.
  - Manifest Gurugram → Churu: dispatch, then receive by scan, after which it closed itself.
  - Manifest Gurugram → Jaipur hub: a wrong scan was refused, and closing with one item missing marked it "Lost / investigating".
  - Delivery run started from the desk, then agent proof of delivery with a drawn signature and an uploaded photo.
  - Failed delivery, then raise and resolve an address-issue exception.
  - A return travelling back on a manifest, then handed to the sender.
  - Failed pickup.
  - Cancelling a manifest.
  - With `OtpMode=CodOnly`: COD delivery with a wrong code (clear message) and then the correct code.
- The public tracking page showed no internal reasons, notes, names or phone numbers for held, lost or delivered shipments.
- Proof image access through the Web proxy:
  - Anonymous visitors are sent to login.
  - Another branch's agent or manager gets 404.
  - The assigned agent, the holding branch manager and admins get the image with `no-store` and `nosniff` headers.
- No console errors and no server errors during these runs.

**Bugs found and fixed during these checks**
- Manifest scan box ignored the first scan after the page loaded. Browsers do not submit on Enter while the submit button is disabled, so a handheld scanner would have missed the first parcel every time.
- Confirming delivery without a signature failed with a generic error. The fix asks the signature pad whether it is empty first.
- On phones, the shipment page scrolled sideways, caused by the hidden photo input.
- Photo tile and scan label styles were overridden by the general label style.
- The manifest hint was missing a space.
- Returning shipments at another branch showed no next-step guidance.

Screenshots are in `phase6-screenshots/`, next to this project folder.

## 12. Security and performance

**Security**
- Every operation checks role policy, then custody or assignment, on the server.
- Agents act only on shipments assigned to them. Staff record only pickups assigned to them.
- Proof files:
  - Stored outside web roots.
  - Read only through an authorised endpoint, with no-store caching.
  - Metadata (including GPS) is stripped.
  - The Web proxy accepts only image content types and adds a sandbox CSP.
- Delivery codes:
  - Stored hashed, never in plain text.
  - Expire, and are limited in both checks and resends.
  - The development sender cannot be used outside Development.

**Performance**
- Queue and run-sheet queries are projections with `AsNoTracking`, using indexes on custody, status and agent/date.
- Manifest candidate lists exclude shipments already loaded, in one query.

## 13. Known gaps (deliberately not faked)

- **No real SMS, email or WhatsApp sender** for delivery codes. That is Phase 7, so keep `OtpMode` at `Disabled` in production until then.
- **To-pay and COD charges:** COD collection is recorded, but freight charges, invoices and cash reconciliation are Phase 7. Run sheets show COD amounts only.
- **Single server only:** local disk storage works for one API server. Several servers need shared storage, such as a network share or blob storage behind `IFileStorage`. No cloud provider is included.
- **No GPS:** no vehicle location or route optimisation. Tracking shows the last recorded scan.
- **No barcode generation for manifests**, though scanning a shipment label works. No transfer of a booking between branches before pickup beyond the Phase 5 admin branch change. No Super Admin role.
- **Run sheets** list each delivery attempt as a stop, so a shipment retried on the same day appears twice, once per visit.
- **Not tested:** Windows/IIS hosting, browsers other than Chromium, real handheld scanners or label printers, real phone cameras, and screen readers.
