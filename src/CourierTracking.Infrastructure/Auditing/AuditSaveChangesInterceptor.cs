using System.Globalization;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CourierTracking.Contracts.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Auditing;

/// <summary>
/// Adds an <see cref="AuditLog"/> row for every audited change (see <see cref="AuditRules"/>) to the same SaveChanges
/// call, so the change and its audit entry are committed or rolled back together.
/// </summary>
public sealed class AuditSaveChangesInterceptor(IAuditActorAccessor actors, TimeProvider time, ILogger<AuditSaveChangesInterceptor> log) : SaveChangesInterceptor
{
    private const int MaxValueLength = 500;
    // Rows this interceptor added to a context. If a save fails and the caller saves again, they are replaced rather than duplicated.
    private static readonly ConditionalWeakTable<DbContext, List<AuditLog>> Pending = new();

    public override InterceptionResult<int> SavingChanges(DbContextEventData eventData, InterceptionResult<int> result) =>
        SavingChangesAsync(eventData, result).AsTask().GetAwaiter().GetResult();

    public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData, InterceptionResult<int> result, CancellationToken ct = default)
    {
        if (eventData.Context is not AppDbContext db) return result;
        var pending = Pending.GetOrCreateValue(db);
        foreach (var stale in pending)
            if (db.Entry(stale).State == EntityState.Added) db.Entry(stale).State = EntityState.Detached;
        pending.Clear();
        if (AuditSuppression.IsActive) return result;

        db.ChangeTracker.DetectChanges();
        var entries = db.ChangeTracker.Entries()
            .Where(e => e.State is EntityState.Added or EntityState.Modified or EntityState.Deleted && AuditRules.ByType.ContainsKey(e.Metadata.ClrType))
            .ToList();
        if (entries.Count == 0) return result;

        var actor = actors.Current;
        var now = time.GetUtcNow().UtcDateTime;
        foreach (var entry in entries)
        {
            var row = await BuildAsync(db, entry, AuditRules.ByType[entry.Metadata.ClrType], actor, now, ct);
            if (row is null) continue;
            db.Add(row);
            pending.Add(row);
        }
        return result;
    }

    public override int SavedChanges(SaveChangesCompletedEventData eventData, int result)
    {
        if (eventData.Context is not null && Pending.TryGetValue(eventData.Context, out var pending)) pending.Clear();
        return result;
    }

    public override ValueTask<int> SavedChangesAsync(SaveChangesCompletedEventData eventData, int result, CancellationToken ct = default) =>
        ValueTask.FromResult(SavedChanges(eventData, result));

    private async Task<AuditLog?> BuildAsync(AppDbContext db, EntityEntry entry, AuditRule rule, AuditActor actor, DateTime now, CancellationToken ct)
    {
        var action = entry.State switch { EntityState.Added => AuditActions.Created, EntityState.Deleted => AuditActions.Deleted, _ => AuditActions.Updated };
        if (action == AuditActions.Created && !rule.AuditCreate) return null;

        var changes = new List<AuditChangeDto>();
        if (action == AuditActions.Updated)
        {
            foreach (var (name, property) in Properties(entry))
            {
                if (!AuditRules.Changed(property) || AuditRules.IsIgnored(rule, name) || (rule.Only is { } only && !only.Contains(name))) continue;
                if (rule.Secret.Contains(name)) { changes.Add(new(name, null, "(changed)")); continue; }
                var (old, current) = (Format(property.OriginalValue), Format(property.CurrentValue));
                if (old != current) changes.Add(new(name, old, current));
            }
            if (changes.Count == 0) return null; // only ignored or unchanged values: nothing an auditor needs
        }
        else if (action == AuditActions.Created && rule.ValuesOnCreate)
        {
            foreach (var (name, property) in Properties(entry))
            {
                if (AuditRules.IsIgnored(rule, name) || property.Metadata.IsPrimaryKey() || property.CurrentValue is null or byte[]) continue;
                changes.Add(new(name, null, rule.Secret.Contains(name) ? "(set)" : Format(property.CurrentValue)));
            }
        }

        string? label = null;
        try { label = await rule.Label(db, entry, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A label is a convenience; the entry is still written with the record id.
            log.LogWarning(ex, "Could not resolve the audit label for {EntityType}.", rule.EntityType);
        }

        return new AuditLog
        {
            OccurredUtc = now,
            Category = AuditCategories.Data,
            Action = action,
            UserId = Truncate(actor.UserId, 450),
            UserName = Truncate(actor.UserName, 256),
            EntityType = rule.EntityType,
            EntityId = Truncate(KeyOf(entry), 100),
            EntityLabel = Truncate(label, 200),
            BranchId = rule.Branch(entry),
            Summary = Truncate(rule.Summary(entry, action), 500),
            Changes = changes.Count == 0 ? null : JsonSerializer.Serialize(changes),
            IpAddress = Truncate(actor.IpAddress, 45),
            CorrelationId = Truncate(actor.CorrelationId, 64),
        };
    }

    /// <summary>Scalar properties, including those inside complex properties (sender, receiver, package) as "Sender.Mobile".</summary>
    private static IEnumerable<(string Name, PropertyEntry Property)> Properties(EntityEntry entry)
    {
        foreach (var p in entry.Properties) yield return (p.Metadata.Name, p);
        foreach (var complex in entry.ComplexProperties)
            foreach (var item in Complex(complex, complex.Metadata.Name))
                yield return item;
    }

    private static IEnumerable<(string, PropertyEntry)> Complex(ComplexPropertyEntry complex, string prefix)
    {
        foreach (var p in complex.Properties) yield return ($"{prefix}.{p.Metadata.Name}", p);
        foreach (var nested in complex.ComplexProperties)
            foreach (var item in Complex(nested, $"{prefix}.{nested.Metadata.Name}"))
                yield return item;
    }

    private static string? KeyOf(EntityEntry entry)
    {
        var key = entry.Metadata.FindPrimaryKey();
        return key is null ? null : string.Join(":", key.Properties.Select(p => Format(entry.Property(p.Name).CurrentValue)));
    }

    internal static string? Format(object? value) => value switch
    {
        null => null,
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        DateTimeOffset d => d.UtcDateTime.ToString("yyyy-MM-dd HH:mm:ss'Z'", CultureInfo.InvariantCulture),
        DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        decimal m => m.ToString(CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        byte[] => "(binary)",
        IFormattable f => f.ToString(null, CultureInfo.InvariantCulture),
        _ => Truncate(value.ToString(), MaxValueLength),
    };

    private static string? Truncate(string? value, int max) => value is null || value.Length <= max ? value : value[..(max - 1)] + "…";
}

/// <summary>
/// Turns data auditing off for the current async flow. Used only for bulk reference data loaded at startup (location
/// masters, default templates, development demo data), which would otherwise add thousands of "created by system" rows.
/// </summary>
public static class AuditSuppression
{
    private static readonly AsyncLocal<bool> Active = new();
    public static bool IsActive => Active.Value;

    public static IDisposable Begin()
    {
        var previous = Active.Value;
        Active.Value = true;
        return new Scope(previous);
    }

    private sealed class Scope(bool previous) : IDisposable
    {
        public void Dispose() => Active.Value = previous;
    }
}
