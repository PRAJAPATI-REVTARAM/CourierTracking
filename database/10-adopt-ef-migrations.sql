/*
  10 — Adopt EF Core migrations
  ------------------------------------------------------------------------------------------------
  Databases built before this release (EnsureCreated or upgrade scripts 04–09) have the full schema
  but no __EFMigrationsHistory table, so 'dotnet ef database update' would try to create every table
  again. This script records the first migration (InitialCreate) as already applied.

  Run it ONCE, after script 09, on a backed-up database, with both apps stopped. Running it again is safe.
  It refuses to do anything unless the Phase 7 schema (script 09) is present.

  Afterwards, apply later schema changes with migrations (see docs/Deployment/README.md):
      dotnet ef database update --project src/CourierTracking.Infrastructure
  or a reviewed script from:
      dotnet ef migrations script --idempotent --project src/CourierTracking.Infrastructure

  New, empty databases do not need this script: the migrations create everything.
*/
SET XACT_ABORT ON;
SET NOCOUNT ON;

IF OBJECT_ID(N'dbo.Shipments') IS NULL
BEGIN
    PRINT 'No CourierTracking tables found. Nothing to adopt: create the database with "dotnet ef database update" instead.';
    RETURN;
END;

IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentCharges_RateCardId' AND object_id = OBJECT_ID(N'dbo.ShipmentCharges'))
BEGIN
    RAISERROR('This database is older than Phase 7. Run the upgrade scripts 04 to 09 first, then this script.', 16, 1);
    RETURN;
END;

BEGIN TRANSACTION;

IF OBJECT_ID(N'dbo.__EFMigrationsHistory') IS NULL
BEGIN
    CREATE TABLE dbo.[__EFMigrationsHistory] (
        [MigrationId] nvarchar(150) NOT NULL,
        [ProductVersion] nvarchar(32) NOT NULL,
        CONSTRAINT [PK___EFMigrationsHistory] PRIMARY KEY ([MigrationId])
    );
END;

IF NOT EXISTS (SELECT 1 FROM dbo.[__EFMigrationsHistory] WHERE [MigrationId] = N'20261212123431_InitialCreate')
BEGIN
    INSERT INTO dbo.[__EFMigrationsHistory] ([MigrationId], [ProductVersion]) VALUES (N'20261212123431_InitialCreate', N'10.0.16');
    PRINT 'Recorded InitialCreate as applied. Now run "dotnet ef database update" to apply later migrations.';
END
ELSE
    PRINT 'InitialCreate is already recorded. Nothing to do.';

COMMIT TRANSACTION;
