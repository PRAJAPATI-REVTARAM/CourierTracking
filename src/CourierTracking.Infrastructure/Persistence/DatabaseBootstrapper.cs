using CourierTracking.Infrastructure.Notifications;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Brings the database schema up to date and creates the reference data every environment needs
/// (roles, location masters, billing settings, message templates and the first administrator).
/// Every step is idempotent, so it is safe on every start.
/// </summary>
public sealed class DatabaseBootstrapper(
    AppDbContext db,
    RoleManager<IdentityRole> roles,
    UserManager<AppUser> users,
    ILogger<DatabaseBootstrapper> logger)
{
    /// <summary>The roles the application authorizes against.</summary>
    public static readonly string[] Roles = ["Admin", "BranchManager", "Staff", "DeliveryAgent"];

    /// <summary>The first migration. Databases built before migrations existed (scripts 04–09) are recorded at this point.</summary>
    public const string InitialMigration = "20261212123431_InitialCreate";

    /// <summary>
    /// Applies pending migrations when <paramref name="applyMigrations"/> is true; otherwise refuses to start
    /// against a database whose schema is behind the code, naming the command to run.
    /// </summary>
    public async Task MigrateAsync(bool applyMigrations, CancellationToken ct = default)
    {
        if (applyMigrations)
        {
            await AdoptLegacyDatabaseAsync(ct);
            await db.Database.MigrateAsync(ct);
            return;
        }

        var pending = (await db.Database.GetPendingMigrationsAsync(ct)).ToList();
        if (pending.Count == 0) return;
        throw new InvalidOperationException(
            $"The database schema is behind this version ({pending.Count} pending migration(s): {string.Join(", ", pending)}). " +
            "Back up the database, then run 'dotnet ef database update' or the script from 'dotnet ef migrations script --idempotent' " +
            "(see docs/Deployment/README.md). Databases created before migrations were introduced need database/10-adopt-ef-migrations.sql first.");
    }

    /// <summary>
    /// A database created with EnsureCreated or upgrade scripts 04–09 has the full schema but no migration history,
    /// so MigrateAsync would try to create every table again. Record InitialCreate as applied instead, but only when
    /// the schema is verifiably at the Phase 7 level; an older database must run the upgrade scripts first.
    /// </summary>
    private async Task AdoptLegacyDatabaseAsync(CancellationToken ct)
    {
        if (!await db.Database.CanConnectAsync(ct)) return; // MigrateAsync creates the database.
        var state = await db.Database.SqlQueryRaw<LegacyState>("""
            SELECT CAST(CASE WHEN OBJECT_ID(N'dbo.__EFMigrationsHistory') IS NULL THEN 0 ELSE 1 END AS bit) AS HasHistory,
                   CAST(CASE WHEN OBJECT_ID(N'dbo.Shipments') IS NULL THEN 0 ELSE 1 END AS bit) AS HasTables,
                   CAST(CASE WHEN EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_ShipmentCharges_RateCardId'
                        AND object_id = OBJECT_ID(N'dbo.ShipmentCharges')) THEN 1 ELSE 0 END AS bit) AS IsPhase7
            """).SingleAsync(ct);
        if (state.HasHistory || !state.HasTables) return;
        if (!state.IsPhase7)
            throw new InvalidOperationException(
                "This database predates Phase 7 and has no migration history. Back it up and run the upgrade scripts in database/ (04 to 09) first.");

        var history = db.GetService<IHistoryRepository>();
        await db.Database.ExecuteSqlRawAsync(history.GetCreateIfNotExistsScript(), ct);
        await db.Database.ExecuteSqlRawAsync(history.GetInsertScript(new HistoryRow(InitialMigration, ProductInfo.GetVersion())), ct);
        logger.LogWarning("Existing database had no migration history; recorded {Migration} as applied.", InitialMigration);
    }

    /// <summary>Roles, location masters, billing settings and message templates. Adds only what is missing.</summary>
    public async Task SeedReferenceDataAsync(CancellationToken ct = default)
    {
        foreach (var role in Roles)
            if (!await roles.RoleExistsAsync(role))
            {
                var created = await roles.CreateAsync(new IdentityRole(role));
                if (!created.Succeeded) throw new InvalidOperationException($"Role {role} could not be created: {Describe(created)}");
            }
        // Thousands of reference rows on a new database: loaded without per-row audit entries.
        using (Auditing.AuditSuppression.Begin())
        {
            await LocationMasterSeeder.SeedAsync(db, ct);
            await DefaultNotificationTemplates.SeedAsync(db, ct);
        }
    }

    /// <summary>
    /// Creates the first administrator from configuration when the account does not exist yet. An existing account is
    /// never changed (its password is not reset), so the variables can be removed once the administrator has signed in.
    /// </summary>
    public async Task<bool> EnsureAdministratorAsync(string? email, string? password, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(email) || string.IsNullOrWhiteSpace(password))
        {
            if ((await users.GetUsersInRoleAsync("Admin")).Count == 0)
                logger.LogWarning("No administrator account exists. Set COURIER_ADMIN_EMAIL and COURIER_ADMIN_PASSWORD and restart to create one.");
            return false;
        }

        email = email.Trim();
        var user = await users.FindByEmailAsync(email);
        if (user is null)
        {
            user = new AppUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = "Administrator" };
            var created = await users.CreateAsync(user, password);
            if (!created.Succeeded) throw new InvalidOperationException($"Administrator {email} could not be created: {Describe(created)}");
            logger.LogInformation("Created administrator account {Email}.", email);
        }
        if (!await users.IsInRoleAsync(user, "Admin"))
        {
            var assigned = await users.AddToRoleAsync(user, "Admin");
            if (!assigned.Succeeded) throw new InvalidOperationException($"Role Admin could not be assigned to {email}: {Describe(assigned)}");
        }
        return true;
    }

    private static string Describe(IdentityResult result) => string.Join("; ", result.Errors.Select(e => e.Description));

    private sealed record LegacyState(bool HasHistory, bool HasTables, bool IsPhase7);
}
