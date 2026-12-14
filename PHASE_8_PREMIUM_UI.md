# Phase 8: Premium UI (master specification §5, §16; Phase 8)

## 1. Requirement understanding

Phase 8 asks for a full design system, responsive components, light and dark mode, charts and UI refinements. I first audited the portal against §5 (dashboard analytics) and §16 (layout, components, dark mode, shipment table, mobile). Most of it was already built in Phases 4–7:

- Design tokens.
- The KPI cards and daily trend chart.
- Filters, pagination, column visibility, bulk selection and export on the shipment table.
- The multi-step shipment form.
- Toasts, confirmation dialogs, skeletons and empty states.
- A responsive sidebar.

This phase fills the gaps the audit found:

| Gap (spec) | What was missing | Now |
|---|---|---|
| §5 monthly booking chart, revenue trends, delivery success rate, SLA compliance | Only a daily chart for the selected period | A **Last 12 months** section with three charts, each with a table view |
| §16 top navigation: notification bell | No bell | An **alerts bell**, scoped to the user's role, branch and assignments |
| §16 dark mode: "persist the selected theme for each user" | Theme kept per browser only (cookie) | **Light / Dark / System** saved on the account; System follows the device |
| §16 searchable dropdowns | City chosen through three cascading drop-downs | A **searchable city picker** (ARIA combobox) |
| §16 date range picker | Plain from/to date inputs | A **date-range picker** with presets on the shipment and invoice lists |
| §16 keyboard accessibility, readable contrast in both modes | Menus did not close on Escape or an outside click; several public-page texts below 4.5:1 | Every menu and popover closes on Escape (focus returns to its button) and on an outside click. **axe-core reports no violations** on 28 pages × 2 themes × 2 viewports |

## 2. Architecture and design decisions

- **Charts are plain SVG and HTML in Razor**, with no chart library. ApexCharts would have added a JavaScript dependency and a Blazor wrapper package, and the charts needed are simple. They follow the dataviz rules used since Phase 5:
  - The validated blue/aqua pair: light mode checked against `#ffffff`, dark mode against `#111b2d`. The aqua contrast warning in light mode is answered by the table view on every chart.
  - Text is always in text colours, never the series colour.
  - 2 px lines and 8 px dots with a surface ring; bars at most 24 px wide with rounded tops.
  - One axis per chart.
  - A legend for two series, and one tooltip per point that lists both values.
  - Hover and keyboard focus show the same tooltip; line charts also show a crosshair.
- **Revenue is a column chart.** As lines, invoiced and collected sat on top of each other in most months and hid each other.
- **Alerts are computed, not stored.** `GET /me/alerts` runs counts over the same scope rules as the lists it links to:
  - pickup and delivery desks follow custody (the branch holding the shipment);
  - staff and delivery agents see their own assignments;
  - invoices follow the billing branch.

  There is no new table and nothing to mark as read. When the underlying work is done, the alert disappears. The bell refreshes every minute and whenever it is opened. Screen readers hear a short message only when the number of alerts changes.
- **The theme stays a cookie, with the account as the source.**
  - Signing in copies the saved theme into the `ct_theme` cookie, so the server renders the right colours on the first response, with no flash.
  - For "System", the Web app asks the browser for the `Sec-CH-Prefers-Color-Scheme` client hint (Chromium sends it). In browsers that don't, the page switches after it loads.
  - The page then follows the device if it changes between light and dark while open.
- **One small JavaScript helper for popovers** (`ctPortal.dismiss`, wrapped by the C# `Dismisser` class) closes the bell, theme menu, profile menu, columns menu, date-range picker and city list on Escape or an outside press.
- **The city picker loads the active cities once per session** (`CityDirectory`, refreshed after 5 minutes) and filters them on the server side of the Blazor circuit. There are 109 cities today, so this is cheaper than a search request per keystroke. Matching order:
  1. names starting with the text;
  2. names containing it;
  3. a matching state or PIN code.
- **Development-only demo history** (`SeedHistoryAsync` in `DevelopmentShipmentSeed` and `DevelopmentBillingSeed`) gives the twelve-month charts something to show:
  - 180 completed shipments for six business accounts, January to early November;
  - monthly account invoices with payments.

  Each seed runs once, only in Development, and is labelled demo data.

## 3. Database

One EF Core migration, `20261212132327_AddUserThemePreference`. It adds `AspNetUsers.ThemePreference varchar(10) NULL`. The change is additive and nullable, and it was applied to the Phase 7 development database on start-up without problems. The idempotent script for it was generated and checked:

```sql
ALTER TABLE [AspNetUsers] ADD [ThemePreference] varchar(10) NULL;
```

No other schema changes. The trends and alerts read existing tables and indexes.

## 4. Files

**New**
- `src/CourierTracking.Infrastructure/Queries/TrendQueries.cs`: month-by-month counts and amounts, months computed in the business time zone.
- `src/CourierTracking.Infrastructure/Queries/AlertQueries.cs`: the bell's counts.
- `src/CourierTracking.Api/Endpoints/MeEndpoints.cs`: `/me/alerts` and `/me/preferences`.
- `src/CourierTracking.Infrastructure/Persistence/Migrations/20261212132327_AddUserThemePreference*.cs`.
- `src/CourierTracking.Web/Components/Portal/Charts/`: `ColumnChart`, `LineChart`, `ChartTable`, `ChartModels`.
- `src/CourierTracking.Web/Components/Layout/NotificationBell.razor(.cs)`.
- `src/CourierTracking.Web/Components/Shared/CityPicker.razor(.cs)`, `DateRangePicker.razor(.cs)` and `BrandMark.razor`.
- `src/CourierTracking.Web/Services/Dismisser.cs` and `CityDirectory.cs`.
- Tests:
  - `tests/CourierTracking.IntegrationTests/DashboardTrendsApiTests.cs` and `AlertsApiTests.cs`;
  - `tests/CourierTracking.UnitTests/Web/PortalHelpersTests.cs`.

**Changed**
- Dashboard (new section).
- `MainLayout`: bell, theme menu, menus that close on Escape and outside clicks, public theme toggle drawn as an icon.
- `App` / `Routes`: theme choice plus the resolved theme.
- `ThemePreference`.
- Web `Program.cs`:
  - the sign-in copies the saved theme into the cookie;
  - the `Accept-CH` header;
  - `CityDirectory` registration;
  - the demo-history seed calls.
- Shipments (date-range picker; the columns menu closes on Escape and outside clicks).
- Invoices (date-range picker).
- Shipment form, branch form and scan location (city picker).
- `portal.css`, `app.css`, `tracking.css` (new components, contrast fixes, reduced motion on the public site).
- `portal.js` (popover dismissal, combobox keys, theme/system watcher).

**Removed**
- `LocationSelector.razor(.cs)` (replaced by `CityPicker`) and its CSS.

## 5. NuGet packages

None added. The unit test project now references the Web project, to test `CityDirectory`, `ThemePreference` and the chart scale.

## 6. API

| Endpoint | Roles | Notes |
|---|---|---|
| `GET /api/v1/dashboard/trends?months=12&branchId=` | Admin, BranchManager | `months` 1–24 (400 otherwise). Managers always get their own branch; an admin's unknown branch gives 404 |
| `GET /api/v1/me/alerts` | any signed-in staff | `{ generatedUtc, items: [{ key, severity, count, oldestUtc }] }`; only alerts with a count above zero |
| `GET /api/v1/me/preferences` | any signed-in staff | `{ theme }`; `system` until the user chooses |
| `PUT /api/v1/me/preferences` | any signed-in staff | `{ theme: light \| dark \| system }`: 204, or 400 for anything else |

Alert keys and who sees them:

| Key | Seen by |
|---|---|
| `exceptions` | Admin, Manager, Agent |
| `failed-notifications` | Admin, last 7 days |
| `delayed` | all roles, own scope |
| `failed-deliveries` | Admin, Manager, Agent |
| `failed-pickups` | Admin, Manager |
| `cod-not-deposited` | Admin, Manager; collected more than 24 h ago |
| `overdue-invoices` | Admin, Manager |
| `unscheduled-pickups` | Admin, Manager |
| `inbound-manifests` | Admin, Manager |
| `my-pickups` | Staff |
| `my-deliveries` | Agent |

## 7. Blazor UI

- **Dashboard → Last 12 months.** The branch filter applies; the period filter does not, and the section says so. Each chart:
  - has a legend;
  - shows the same tooltip on hover and keyboard focus;
  - can be opened as a table ("Show as table").

  The current month is still in progress, so its rates can dip.
- **Alerts bell.** The badge shows the number of alert types, coloured by the most serious one. Each row links to the filtered page where the work is done. On phones the panel spans the screen.
- **Theme menu.** Light, Dark and System, applied at once and saved to the account. On failure, the theme is still applied in this browser and a toast says it was not saved.
- **City picker.** Type part of a city, state or PIN code:
  - arrow keys, Home and End move through the list;
  - Enter picks the highlighted city, and does not submit the form while the list is open;
  - Escape or Tab closes the list.

  Leaving the field without picking keeps the previous city. The optional "scan city" can be cleared.
- **Date-range picker.** Presets: Any date, Today, Yesterday, Last 7 / 30 days, This month, Last month. A custom range is checked: start on or before end, no future dates.
- **Brand mark.** The logo tile looked empty. The symbol was there, but the rule that colours "Tracking" blue also coloured it blue, on its blue tile. It is now an SVG drawn white.

## 8. Validation and errors

- **Trends:** `months` is range-checked, and an unknown branch gives 404.
- **Preferences:** only the three theme values are accepted. The value is written with a single `UPDATE`, so it cannot clash with an administrator editing the account at the same time.
- **Alerts:** if loading fails, the bell keeps the last list and shows "last refresh failed"; nothing is thrown at the user.
- **City picker:** if the cities cannot be loaded, the field is disabled with a message.

## 9. Testing

Run on Linux with .NET SDK 10.0.116 and SQL Server 2022 (Docker):

| Suite | Result |
|---|---|
| Unit | **247 passed** (was 217): city search order, theme rules, chart axis steps |
| Architecture | **7 passed** (including no `@code`/`@inject` in `.razor` files) |
| Integration (SQL Server) | **82 passed** (was 77): trends per branch scope and validation; alerts per role and branch; theme saved per user and validated; sign-in required |

The solution builds with 0 warnings and 0 errors.

**Browser checks (Playwright, Chromium):**
- **End to end:**
  1. The branch manager books a shipment, choosing both cities with the new picker.
  2. They assign pickup staff and confirm the pickup.
  3. The public page shows "Picked up" and no phone number or address.
- **Alerts:** shown for admin and delivery agent; Escape and outside click close the panel; links navigate; phone layout checked.
- **Theme:**
  - choosing a theme takes effect at once and survives a reload;
  - "System" follows an emulated change of the device setting;
  - signing in on a fresh browser picks up the saved theme;
  - with "System" and a dark device, the server's first response was already dark (client hint received).
- **City picker:** typing, arrow keys plus Enter, mouse pick, no-match message, Escape and outside click.
- **Date-range picker:** presets, an invalid custom range, a valid custom range, Escape.
- **Columns menu:** Escape closes it.
- **Accessibility:** axe-core 4.14 (WCAG 2.0/2.1 A and AA plus best practice) on:
  - 8 public and 20 staff pages, in light and dark, at 1440 px and 390 px: **no violations**;
  - the bell, theme menu, profile menu, date-range picker, columns menu, open city list and chart table views, in both themes: **no violations**.

  Fixes along the way:
  - public text contrast (muted text, eyebrows, the "LOGISTICS CLOUD" tag, dark-mode links, login feature lines, the success chip);
  - heading order on Services;
  - chart focus targets;
  - accessible names for the phone-width quick-add and profile buttons;
  - keyboard-reachable scrolling tables.

Screenshots are in `phase8-screenshots/`.

## 10. Build and run

Unchanged from Phase 7. Start the API and the Web app, then:
- Development applies the new migration on start.
- Elsewhere, run `dotnet ef database update --project src/CourierTracking.Infrastructure` first; see `docs/Deployment/README.md` → *Phase 8 upgrade*.

## 11. Security and performance

- **Alerts** reuse `OperatorScope`, so the bell never counts work a user could not open. It makes about ten small `COUNT` queries per refresh, once a minute per open portal tab.
- **Trends:**
  - one grouped query per series;
  - SLA is computed in memory from (delivered, expected) pairs for the period: about 200 rows of demo data, but proportional to deliveries in production. It is listed below.
- **Theme preference:** the cookie holds only `light`, `dark` or `system`, is not HttpOnly (the page reads it) and carries nothing sensitive.

## 12. Not done, and limits

- **SLA query on large volumes:** SLA compliance loads delivered/expected dates for the twelve months into memory. Fine for thousands of deliveries a month; for much larger volumes it should become a SQL aggregate. Not measured at scale.
- **Alerts are counts, not a message history.** There is no read/unread state and no per-user alert settings. Customer notification preferences (Phase 7) are unchanged.
- **City list caching:** a city added under Location masters appears in pickers within 5 minutes or on reload.
- **Dashboard period filter** still uses the existing segmented control (Today, Yesterday, Last 7 / 30 days, Custom), which matches §5's list. The new date-range picker is used on the shipment and invoice lists.
- **Unchanged from earlier phases:**
  - public pages use interactive server rendering, not static SSR;
  - no Excel or server-generated PDF;
  - reports, customers and Super Admin modules are not built.
- **Not tested:**
  - browsers other than Chromium, including the client-hint path; other browsers correct the theme after load, which is untested;
  - real screen readers; axe checks rules, not the experience;
  - Windows/IIS hosting.
- The demo database now contains the extra history and the five shipments booked by the browser test (CRX2026000228–232).
