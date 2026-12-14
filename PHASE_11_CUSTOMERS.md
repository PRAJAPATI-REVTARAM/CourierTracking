# Phase 11 — Customer accounts (master specification §10)

After the reports module (Phase 10), the largest piece of the master specification still missing was the customer module (§10). It was also a gap in billing (§11): invoices could only bill whoever was typed on the shipment, and there were no credit limits or customer-specific prices. This phase builds customer accounts and connects them to booking, pricing, invoicing and reports.

## 1. What §10 asks for and what is built

| §10 item | Built |
|---|---|
| Individual customers | Account type **Individual**: name, mobile, optional email, notes. |
| Business customers | Account type **Business**: business name, contact person, mobile, email, GSTIN. |
| Customer profiles | Account code `CUS-000001` (from the locked document counter), status (Active, On hold, Closed), home branch or company-wide. |
| Contact information | Mobile and email on the account; up to 20 addresses, each with a label, contact name and mobile. Exactly one address is the default. |
| Shipment history | **Shipments** tab on the account page. The shipment list and CSV export take `customerId`. |
| Customer-specific pricing | Either a **freight discount** (0–50 % off the standard rate card) or **contract rates** per service and zone (base weight and price, step weight and price, minimum charge). A contract rate replaces the standard card for that service and zone. Fuel surcharge, COD charge and GST still apply as usual. |
| Credit limits | Credit limit and payment terms per account. A booking that would take the account over its limit is refused (see §3). |
| Outstanding payments | Outstanding, overdue, not yet invoiced and credit available on the account page; a new **Outstanding payments** report with aging buckets. |
| Customer activity history | **Activity** tab: account changes, notes, bookings, invoices and payments, newest first. Account changes are also written to the audit log. |

Also changed:
- **Booking:** the shipment form has a customer picker on its first step. Choosing an account fills the sender and origin city from the default address, prices the booking with the account's rates and shows the credit available. `/admin/new?customer={id}` opens the form with the account chosen.
- **Invoicing:** bookings linked to an account are invoiced to the account: its name (with the contact person for businesses), default address, GSTIN, and its payment terms for the due date. The new-invoice page can be filtered by account.
- **Customer shipment report:** now one row per account, with walk-in bookings still grouped by sender company or name. It has a new Account column.
- **Navigation:** a **Customers** item under "Customers & billing" for administrators, branch managers and staff.

Not built in this phase: the **Customer role** and a self-service portal where customers sign in to see their own shipments (§3, §20.7).

## 2. Who can do what

| Action | Admin | Branch manager | Staff | Delivery agent |
|---|---|---|---|---|
| See accounts | All | Own branch and company-wide | Own branch and company-wide | No |
| Open an account | Yes, for any branch or company-wide | Yes, for own branch | Yes, for own branch | No |
| Edit profile, addresses, add notes | Yes | Own branch's accounts | Own branch's accounts | No |
| Put on hold or release | Yes | Own branch's accounts | No | No |
| Close or reopen | Yes | No | No | No |
| Credit limit, payment terms, discount, contract rates | Yes | No | No | No |
| Book for an account | Yes | Accounts they can see | Accounts they can see | No |

- The server enforces every rule. Another branch's account answers **404**, the same as a shipment outside your scope.
- **Company-wide** accounts (no home branch) can be used by every branch. Each branch sees only its own bookings for them; the balance owed and credit are the whole account's.
- Duplicate checks: one open account per mobile number (compared on the last 10 digits, so `+91 98111 40001` and `9811140001` match), and one account per GSTIN.

## 3. Credit and pricing rules

- **Exposure** = unpaid invoice balances + priced bookings not yet invoiced (cancelled and to-pay bookings excluded). It is counted across all branches.
- **Credit limit 0** means the customer pays as they book; nothing is checked.
- A booking is refused with **409** if exposure plus the booking's total would exceed the limit. The message says how much is owed and how to proceed (record a payment, raise the limit, or book it as To pay).
- **To pay** bookings are not checked, because the receiver pays.
- **Unpriced bookings** (no rate card for the service and zone) are not checked, because there is no amount yet. Once they are priced, they count.
- Editing a booking runs the check again if the account changes, the total goes up, or the payment mode changes from To pay.
- **Accounts on hold or closed** cannot be booked for.
- **Repricing:** linking, changing or removing the account on an existing booking reprices it. Changing an account's rates or discount does **not** reprice bookings already made; use Reprice on the shipment.
- **Invoices:** a single invoice cannot mix account bookings with walk-in bookings, or bookings of two different accounts. Due date = issue date + the account's payment terms (or the company standard when the account has none).

## 4. Database

One additive migration, `Phase11Customers`:
- New tables: `Customers`, `CustomerAddresses`, `CustomerRates`, `CustomerActivities`.
- New nullable columns: `Shipments.CustomerId`, `Invoices.CustomerId`, `ShipmentCharges.CustomerRateId`; and `ShipmentCharges.FreightDiscountPercent` (default 0).
- Indexes: unique account code, unique GSTIN when present, mobile, branch/status/name, and filtered indexes for an account's bookings and invoices.
- Foreign keys use `Restrict`, so an account with bookings or invoices cannot be deleted. Accounts are closed, not deleted.

Existing shipments and invoices are left as they are (no account). Nothing is dropped or rewritten.

## 5. API

All under `/api/v1/customers`, policy `CustomersView` (Admin, BranchManager, Staff):

| Method | Path | Notes |
|---|---|---|
| GET | `/customers?q&type&status&branchId&page&pageSize` | Default hides closed accounts; `status=all` shows them. Admin `branchId=00000000-…` lists company-wide accounts. |
| GET | `/customers/lookup?q` | Open accounts for the booking picker, with the default sender and credit available. |
| POST | `/customers` | Idempotent (`Idempotency-Key`). Returns 201 with the account. |
| GET / PUT | `/customers/{id}` | PUT needs the `RowVersion` the GET returned (409 if someone else changed it). |
| PUT | `/customers/{id}/terms`, `/customers/{id}/status`, `/customers/{id}/rates` | See §2 for who may call each. |
| POST / PUT / DELETE | `/customers/{id}/addresses[/{addressId}]` | |
| GET | `/customers/{id}/activity` | Invoices and payments only for callers who can see billing. |
| POST | `/customers/{id}/notes` | |

Also: `POST/PUT /shipments` take `customerId` (on PUT, omit it to keep the account, send an empty GUID to remove it). `GET /shipments`, `/shipments/export`, `/invoices` and `/invoices/uninvoiced` take `customerId`. New report kind `outstanding`.

## 6. How it was checked

All of this was run on Linux with .NET SDK 10.0.116 and SQL Server 2022 in Docker.

- **Build:** the whole solution builds with 0 warnings and 0 errors.
- **Tests:** 464 pass — 340 unit, 7 architecture and 117 integration against SQL Server, none skipped. New in this phase:
  - 25 unit tests: profiles, mobile normalisation, addresses, contract-rate and discount pricing, credit checks, holds, invoice due dates.
  - 6 integration tests: branch visibility and roles, duplicate checks, discount and contract pricing, linking and unlinking on edit, credit limits, to-pay bookings, mixed-invoice refusal, account invoices (bill-to, GSTIN, due date), payments freeing credit, activity and audit, addresses, company-wide accounts across branches, and both customer reports (aging buckets, branch isolation, paid invoices dropping out).
- **Migration on real data:** I restored a copy of the Phase 10 demo database (232 shipments, 101 invoices) and ran `dotnet ef database update`. It took about 3.5 seconds. All shipments and invoices were kept. The resulting schema (657 columns, indexes and foreign keys) is identical to a database created from scratch. Running the update a second time changed nothing.
- **Browser (Chromium, Playwright), as manager, administrator and staff:**
  - Opened a business account with an address. A second account with the same mobile was refused with the message naming the existing account.
  - Set a ₹5,000 limit, 30-day terms and a 10 % discount as administrator.
  - Booked for the account from `/admin/new?customer=…`: the sender filled from the account, the quote showed "Standard rate less 10 % customer discount" and freight of ₹526.50.
  - Account tabs, including arrow, Home and End keys.
  - Issued an invoice to the account: billed to "Neha Sharma, Sharma Textiles" with the GSTIN and a due date 30 days out. Credit available then showed ₹4,301.07.
  - Hold: the picker warned and bookings were refused. Release worked.
  - Staff saw the account but no hold, terms or pricing controls.
  - No browser console errors.
- **Accessibility:** axe-core (WCAG 2.1 A/AA and best practice) on 14 customer, booking, invoice and report pages, plus the four dialogs and the open picker, in light and dark, at 1440 px and 390 px: 0 violations, no sideways scrolling on phones. Every dialog closes with Escape.

Screenshots are in `phase11-screenshots/`.

## 7. Limits and still to do

- **Duplicate mobiles** are matched on the last 10 digits. Two different foreign numbers that share their last 10 digits would be treated as the same.
- **Existing bookings are not repriced** when an account's rates or discount change.
- **No bulk import** of customers, and no merge of duplicate accounts.
- **The customer report** groups walk-in bookings by sender company or name, as before; only account bookings are grouped reliably.
- **Not tested:** very large customer lists, Windows/IIS hosting, browsers other than Chromium, screen readers.
- **Still not built from the master specification:** the Super Admin and Customer roles, the customer self-service portal, fine-grained permissions, configurable status tables, and WhatsApp.

## 8. Upgrading

1. Back up the database and stop both apps.
2. Run:
   ```bash
   dotnet ef database update --project src/CourierTracking.Infrastructure
   ```
   Or give your DBA `dotnet ef migrations script --idempotent --project src/CourierTracking.Infrastructure -o migrate.sql`.
   In Development the Web app applies it on start.
3. Deploy both apps. No new settings are needed.
4. Administrators: open accounts for regular customers, then set credit limits, terms and rates under **Customers**.
