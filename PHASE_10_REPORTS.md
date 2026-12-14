# Phase 10 — Reports module (master specification §13)

Phase 9 was the last phase in the master specification's plan. The biggest piece the specification asks for that was still missing was the reporting module (§13). This phase builds it.

## 1. What was asked and what is built

§13 asks for 13 reports. Each one needs advanced filters, date ranges, server-side pagination, Excel, CSV and PDF export, and print-friendly views. All 13 are built on one shared report engine:

| Report | Area | Period by | Filters | One row per |
|---|---|---|---|---|
| Daily booking | Operations | Booking date | branch, service, payment mode | Day (every day in the period, including empty ones) |
| Shipment status | Operations | Booking date | branch, service, payment mode | Current status, in lifecycle order |
| Pending delivery | Operations | — (current position) | branch, open status, service, payment mode, search | Open shipment, oldest expected date first |
| Delayed shipment | Operations | — (current position) | branch, open status, service, search | Overdue open shipment, most overdue first |
| Return shipment | Operations | Return start date | branch, return status, reason, search | Returned or returning shipment |
| Delivery performance | Performance | Delivery date | branch, service; group by service, destination city or branch | Group |
| Branch performance | Performance | Booking, delivery and invoice dates | branch | Branch (all active branches listed) |
| Staff performance | Performance | Attempt date | branch, pickup staff or delivery agents | Field staff member (people with no attempts included) |
| Revenue | Finance | Invoice date | branch; group by day, month or branch | Group |
| COD collection | Finance | Collection date | branch, COD status, search | Collection |
| Tax | Finance | Invoice date | branch, include void, search | Invoice, with CGST/SGST/IGST |
| Customer shipment | Customers | Booking date | branch, search | Sender (company, or name when there is none) |
| Audit activity | Compliance | Date | search | Person, category and action (administrators only) |

Every report also returns:
- **Summary figures**, for example bookings, on-time rate, invoiced value or tax.
- **Totals over every matching row**, not just the current page.
- **A note** saying how the figures are counted, for example "void invoices are left out" or "days are business-local".

## 2. Design decisions

- **One engine.** `ReportCatalog` lists each report's filters. `ReportRequest.TryParse` validates every filter once, for both the API and the exports. `ReportTable` collects typed columns, rows, totals and figures. A report is a single query method in `ReportService`.
- **Cells are typed, invariant strings.** Types are text, integer, decimal, money, percent, date and datetime. Each display surface formats them its own way:
  - The portal uses ₹, Indian digit grouping and "dd MMM yyyy".
  - Excel writes real numbers and dates with number formats.
  - The PDF uses ₹ and Indian grouping.
  - CSV keeps the invariant values, so spreadsheets read them correctly in any locale.
- **The work happens in SQL.** Grouping, counting, sums and paging are SQL queries, not loops over loaded rows.
  - Business-local days come from a UTC offset `CASE` (`ReportExpressions.LocalDay`), as on the dashboard.
  - List reports (pending, delayed, returns, COD, tax, customers) are paged in SQL.
  - Summary reports (daily, status, performance, revenue) are aggregated in SQL and then paged in memory. They have at most a few hundred rows.
- **Branch scope is decided on the server.**
  - Administrators can choose any branch.
  - Branch managers always get their own branch, whatever they ask for.
  - Staff and delivery agents get 403.
  - The audit activity report is for administrators only.
- **Exports contain every matching row, up to a limit.** CSV and Excel are capped at 50,000 rows, PDF at 5,000. Over the limit the API answers 400 with the row count instead of sending a cut-off file. Each export is recorded in the audit log: who, which report, which filters, how many rows. The data itself is not recorded.
- **Spreadsheet safety.** CSV and Excel cells are never formulas. Text that starts with `=`, `+`, `-` or `@` is neutralised in CSV and written as plain text in Excel.
- **Licences.**
  - `DocumentFormat.OpenXml` 3.5.1 (Excel) is MIT.
  - `PDFsharp-MigraDoc` is pinned to **6.2.4, which is MIT**. Versions 6.5 and later are AGPL-3.0, and the csproj comment says not to upgrade without a licence review.
  - Noto Sans fonts are embedded under the SIL Open Font License (`Infrastructure/Reports/Fonts/OFL.txt`). The PDF therefore looks the same on any server, and needs no installed fonts.
- **No database changes.** The reports read existing tables. There is no migration and no upgrade script in this phase.

## 3. Files

| Project | Files |
|---|---|
| Contracts | `Api/ReportDtos.cs` (kinds, column types, filters, definition/result DTOs, `ReportQuery`); `Api/ICourierApi.cs` (3 Refit methods) |
| Application | `Features/Reports/ReportCatalog.cs`, `ReportRequest.cs`, `ReportTable.cs` (+ `ReportCell`), `ReportLabels.cs`, `ReportFileWriters.cs` (+ CSV writer) |
| Infrastructure | `Reports/ReportService.cs` + `.Operations.cs`, `.Performance.cs`, `.Finance.cs`; `ReportExpressions.cs`; `XlsxReportWriter.cs`; `PdfReportWriter.cs`; `Fonts/` (Noto Sans Regular/Bold, OFL); registration in `Services.cs` |
| API | `Endpoints/ReportEndpoints.cs`; `ReportsView` policy (Admin, BranchManager) in `Authorization/ApiPolicies.cs`; mapped in `Program.cs` |
| Web | `Components/Pages/Admin/Reports/` — `Reports` (catalog), `ReportView` (report), `ReportPrint` (print view), `ReportPageBase` (filters in the address); `Services/ReportFormat.cs`; "Insights → Reports" in the sidebar; styles at the end of `wwwroot/css/portal.css` |
| Tests | `UnitTests/Reports/ReportEngineTests.cs` (46 tests), `IntegrationTests/ReportsApiTests.cs` (16 tests) |

All Razor components keep their C# in `.razor.cs` files. There is no `@code` or `@inject` in any `.razor` file, and `RazorCodeBehindTests` still enforces this.

## 4. API

| Endpoint | What it does |
|---|---|
| `GET /api/v1/reports` | The reports the caller may run, each with its filters and the values every list filter accepts (`choices`) |
| `GET /api/v1/reports/{kind}` | One page of a report: columns, rows, totals, summary, paging, note |
| `GET /api/v1/reports/{kind}/export?format=csv\|xlsx\|pdf` | Every matching row as a file; recorded in the audit log |

The query string and the answers are described in `docs/API/README.md` (section "Reports").

- **Dates:** with no dates a report covers the last 30 days. With only `from` it runs to today; with only `to` it covers that one day. The longest period is 366 days, and the end date can't be in the future.
- **Errors:**
  - Bad filters answer 400 with field errors.
  - An unknown report answers 404.
  - An administrator-only report run by a manager, or any report run by a manager without an active branch, answers 403.

## 5. Portal

- **Reports** (`/admin/reports`, admins and branch managers) shows report cards grouped by Operations, Performance, Finance, Customers and Compliance. Managers see 12 reports; the audit report is hidden from them.
- **Report page** (`/admin/reports/{kind}`) has:
  - Filters drawn from the report's definition: date range picker, branch (administrators), list filters, a group-by switch, include-void and search.
  - Summary tiles, a paged table with right-aligned numbers and a totals row, and the counting note.
  - **CSV**, **Excel** and **PDF** download buttons.
  - Filters are kept in the address, so a filtered report can be bookmarked or shared and opens the same way.
- **Print view** (`/admin/reports/{kind}/print?...`) uses the same filters on a clean A4 sheet.
  - Reports with more than 6 columns print landscape.
  - The header row repeats on every printed page.
  - It shows up to 1,000 rows and says so when there are more. The totals always cover every row.
  - Checked by printing a 103-row report to PDF in Chromium: 5 landscape pages, with the header row on each.

## 6. Verification (what was actually run)

Tested on Linux with .NET SDK 10.0.116 and SQL Server 2022 in Docker.

- **Build:** `dotnet build CourierTracking.slnx` gives 0 warnings and 0 errors.
- **Tests:** 433 in total, all passing.
  - 315 unit tests, including 46 for reports: filter parsing, cell formats, CSV, Excel and PDF writers, and portal formatting.
  - 7 architecture tests.
  - 111 integration tests against SQL Server. The 16 report tests cover the catalog per role, 403 for staff and agents, manager branch forcing, paging and search, filter validation, exports in all 3 formats, formula neutralisation, audit entries, and every report run as both admin and manager.
- **Figures checked against direct SQL** on the demo data (1 Nov – 12 Dec 2026), and all matched:

  | Figure | Value |
  |---|---|
  | Bookings | 61 |
  | COD value | ₹37,489.00 |
  | Invoices | 23, ₹28,713.97 |
  | CGST | ₹1,691.89 |
  | IGST | ₹996.31 |
  | Delivered | 40 |
  | On time | 28 of 40 |
  | Open shipments | 23 |
  | COD collected | 5 collections, ₹14,645.00 |
  | Charges | ₹50,586.99 |

- **Files:**
  - All 13 reports × 3 formats were exported.
  - Every Excel file opens in openpyxl without warnings, with typed numbers and dates, a frozen header and AutoFilter.
  - The PDFs embed Noto Sans, show amounts with ₹, and wide reports are landscape.
- **Production container image:** the rebuilt API image was run in Docker, and the PDF, Excel and CSV exports worked inside it.
- **Browser (Chromium):**
  - Tested as admin and as manager: catalog, filters, group-by, search, paging, all 3 downloads, print view and unknown reports. No console errors.
  - Staff get "Access restricted" and no Reports menu entry.
- **Accessibility:** axe-core found no WCAG 2.1 A/AA or best-practice problems on 9 report pages. That covers the catalog, 7 reports and the print view, in light and dark, at desktop and phone widths, with no sideways scrolling on phones. Fixes made along the way: print-view header and footer contrast, and the print view's main landmark.
- **Packages:** `dotnet list package --vulnerable --include-transitive` reports no vulnerable packages.

## 7. Limits and what is not done

- **Export limits:** CSV and Excel exports stop at 50,000 rows and PDF at 5,000; above that the API asks for narrower filters. The print view shows at most 1,000 rows.
- **Customer report:** there is no customer register yet, so this report groups bookings by sender company, or by sender name when there is no company. The customers module (§10) is still to be built.
- **Revenue "received":** this counts payments recorded against invoices issued in the period, whenever they were paid, so it is not a cash-book view.
- **Branch performance:** counts at the booking branch. "Open now" and "delayed now" are the position today, not at the end of the period.
- **No scheduled or emailed reports, no saved filter sets, no charts inside reports.** The dashboard has the charts.
- **Not tested:**
  - Speed on a large database. The Phase 9 database with 200,000 shipments had been removed. The queries aggregate and page in SQL, but big date ranges have not been timed.
  - Windows/IIS hosting, browsers other than Chromium, real printers and screen readers.

Still missing from the master specification overall (the customers module was added in Phase 11, see `PHASE_11_CUSTOMERS.md`): Super Admin and Customer roles, fine-grained permissions, configurable status tables and WhatsApp.

## 8. Upgrading and running

- **No database change.** Deploy both apps; there are no migration and no upgrade scripts.
- **API only:** the reports use the existing `Operations:TimeZone` setting for business days. No new settings are needed.
- **Run the tests:**

  ```bash
  dotnet test --solution CourierTracking.slnx
  ```

  Integration tests need `COURIER_TEST_SQL`; without it they are skipped.
