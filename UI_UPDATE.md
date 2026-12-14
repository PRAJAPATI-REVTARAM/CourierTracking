# Premium UI update

Updated existing Blazor UI without changing domain, database, or authentication implementation.

## Navigation
- Home `/`
- Track Shipment `/track`
- Services `/services`
- About Us `/about`
- Contact Us `/contact`
- Staff Login `/login`
- Admin Dashboard `/admin` (Admin role)
- Create Shipment `/admin/new` (Admin role)

## Features
Responsive navigation/footer, premium home hero, interactive tracking lookup, redesigned dashboard and login, light/dark theme toggle (session-only, not persisted), and new informational pages. Contact page deliberately does not invent contact details or pretend to submit a form.

## Build
`dotnet restore` then `dotnet build` from solution root. Requires .NET 10 SDK. No compilation performed in the packaging environment.

## Known limitations
Existing starter app is an initial MVP. The UI update does not implement advanced enterprise modules. The theme is not persisted across page reloads. The public tracker continues to use the existing server-side database projection.
