# Country, State and City Masters

## What changed
- Added normalized `Countries`, `States` and `Cities` tables with foreign keys and unique indexes.
- Added India with state/UT and starter city records for common courier destinations.
- Added Admin > Location Masters (`/admin/locations`) to add and activate/deactivate cities.
- Added reusable cascading country → state → city selector.
- Replaced free-text city entry on shipment creation and branch creation with master-backed selectors.
- Replaced the operational scan city input with a master-backed city selector.
- Existing shipment and branch city text fields are retained for compatibility. New records also store nullable CityId foreign keys for branch, shipment origin and shipment destination.

## Existing SQL Server database upgrade
1. Take a database backup.
2. Open `database/04-location-masters-upgrade.sql` in SQL Server Management Studio.
3. Select the existing CourierTracking database and execute the script.
4. Start the .NET 10 Web project.

The SQL upgrade creates the master tables, adds nullable city foreign-key relationships to branches and shipment origin/destination, and seeds India, all States/UTs, and the included city list. It does not delete or rewrite existing shipment or branch city text.

## New development database
The Development bootstrap calls `EnsureCreated` and `LocationMasterSeeder.SeedAsync`, so the master schema and initial India data are created automatically for a fresh database.

## Add additional locations
Sign in as Admin and open **Location Masters**. Choose a country and state, add the city, and it becomes available in branch, shipment and scan-city selectors. The initial city list is a starter dataset, not an exhaustive official postal directory.
