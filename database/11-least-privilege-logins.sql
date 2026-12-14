/*
  Least-privilege SQL Server logins for CourierTracking.            Run as a sysadmin with sqlcmd; safe to run again.

    sqlcmd -S <server> -U sa -C -b -I -i database/11-least-privilege-logins.sql ^
      -v DatabaseName="CourierTrackingDb" AppLogin="courier_app" AppPassword="<strong password>" ^
         MigratorLogin="courier_migrator" MigratorPassword="<another strong password>"

  courier_migrator  Changes the schema. Used only by the migration step (efbundle / dotnet ef database update / the
                    idempotent SQL script), never by the running apps.  Roles: db_ddladmin, db_datareader, db_datawriter.
  courier_app       Used by the Web app and the API at run time. Reads and writes rows in dbo; cannot change the schema,
                    grant permissions or run arbitrary code. Audit log rows can be added but never changed or removed.

  Passwords are passed as variables, not written here. Prefer a secret store (Azure Key Vault, AWS Secrets Manager,
  Kubernetes secrets) for the connection strings. On Azure SQL, create contained users or Entra ID identities instead:
  replace CREATE LOGIN ... / CREATE USER ... FOR LOGIN with CREATE USER ... WITH PASSWORD (or FROM EXTERNAL PROVIDER).
*/
SET NOCOUNT ON;
SET XACT_ABORT ON;

IF DB_ID(N'$(DatabaseName)') IS NULL
BEGIN
    PRINT N'Creating database $(DatabaseName).';
    EXEC (N'CREATE DATABASE [$(DatabaseName)]');
END
GO

USE [master];
IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$(AppLogin)')
    EXEC (N'CREATE LOGIN [$(AppLogin)] WITH PASSWORD = N''$(AppPassword)'', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [$(DatabaseName)]');
ELSE
    EXEC (N'ALTER LOGIN [$(AppLogin)] WITH PASSWORD = N''$(AppPassword)''');

IF NOT EXISTS (SELECT 1 FROM sys.server_principals WHERE name = N'$(MigratorLogin)')
    EXEC (N'CREATE LOGIN [$(MigratorLogin)] WITH PASSWORD = N''$(MigratorPassword)'', CHECK_POLICY = ON, CHECK_EXPIRATION = OFF, DEFAULT_DATABASE = [$(DatabaseName)]');
ELSE
    EXEC (N'ALTER LOGIN [$(MigratorLogin)] WITH PASSWORD = N''$(MigratorPassword)''');
GO

USE [$(DatabaseName)];

IF DATABASE_PRINCIPAL_ID(N'$(MigratorLogin)') IS NULL EXEC (N'CREATE USER [$(MigratorLogin)] FOR LOGIN [$(MigratorLogin)] WITH DEFAULT_SCHEMA = dbo');
ALTER ROLE db_ddladmin   ADD MEMBER [$(MigratorLogin)];
ALTER ROLE db_datareader ADD MEMBER [$(MigratorLogin)];
ALTER ROLE db_datawriter ADD MEMBER [$(MigratorLogin)];

IF DATABASE_PRINCIPAL_ID(N'courier_app_role') IS NULL CREATE ROLE courier_app_role AUTHORIZATION dbo;
-- Row access on the dbo schema covers every table, including tables added by later migrations.
GRANT SELECT, INSERT, UPDATE, DELETE ON SCHEMA::dbo TO courier_app_role;

IF DATABASE_PRINCIPAL_ID(N'$(AppLogin)') IS NULL EXEC (N'CREATE USER [$(AppLogin)] FOR LOGIN [$(AppLogin)] WITH DEFAULT_SCHEMA = dbo');
ALTER ROLE courier_app_role ADD MEMBER [$(AppLogin)];
-- The app must not be a member of any broader role.
IF IS_ROLEMEMBER(N'db_owner', N'$(AppLogin)') = 1 ALTER ROLE db_owner DROP MEMBER [$(AppLogin)];
IF IS_ROLEMEMBER(N'db_ddladmin', N'$(AppLogin)') = 1 ALTER ROLE db_ddladmin DROP MEMBER [$(AppLogin)];
GO

-- The audit trail is append-only for the application. The table exists once migrations have run; run this script again
-- after the first migration (the compose file and docs/Deployment do this) so the DENY is in place.
IF OBJECT_ID(N'dbo.AuditLogs') IS NOT NULL
BEGIN
    DENY UPDATE, DELETE ON dbo.AuditLogs TO courier_app_role;
    PRINT N'Audit log is append-only for courier_app_role.';
END
ELSE PRINT N'dbo.AuditLogs does not exist yet: run this script again after the first migration.';
-- Migration history is the migrator's business only.
IF OBJECT_ID(N'dbo.__EFMigrationsHistory') IS NOT NULL
    DENY INSERT, UPDATE, DELETE ON dbo.__EFMigrationsHistory TO courier_app_role;
GO

PRINT N'Logins ready: $(AppLogin) (application), $(MigratorLogin) (migrations).';
GO
