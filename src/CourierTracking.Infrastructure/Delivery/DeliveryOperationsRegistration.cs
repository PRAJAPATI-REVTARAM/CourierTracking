using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Infrastructure.FileStorage;
using CourierTracking.Infrastructure.Queries;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Delivery;

public static class DeliveryOperationsRegistration
{
    /// <summary>
    /// Phase 6 delivery operations: rules (section "Delivery"), private file storage (section "FileStorage"), the delivery
    /// code sender, the operations and manifest services, read models and the staged-file cleanup job.
    /// Hosts register this after <c>AddOperationsPortal</c>.
    /// </summary>
    public static IServiceCollection AddDeliveryOperations(this IServiceCollection services, IConfiguration config)
    {
        services.AddOptions<FileStorageOptions>().Bind(config.GetSection(FileStorageOptions.SectionName)).ValidateOnStart();
        services.TryAddSingleton<IFileStorage, LocalFileStorage>();
        services.AddHealthChecks().AddCheck<FileStorageHealthCheck>("file-storage", tags: ["ready"]);

        // Development stand-in. A host that registers a real sender first (SMS/email, Phase 7) replaces it.
        services.TryAddSingleton<IDeliveryOtpSender, LoggingDeliveryOtpSender>();
        services.AddOptions<DeliveryOptions>()
            .Bind(config.GetSection(DeliveryOptions.SectionName))
            .ValidateDataAnnotations()
            .Validate<IDeliveryOtpSender, IHostEnvironment>(
                (o, sender, env) => o.OtpMode == OtpMode.Disabled || !sender.IsDevelopmentOnly || env.IsDevelopment(),
                "Delivery:OtpMode needs an SMS or email sender outside Development. Keep it Disabled until a sender is configured.")
            .ValidateOnStart();

        services.TryAddScoped<ShipmentOperations>();
        services.TryAddScoped<ManifestService>();
        services.TryAddScoped<DeliveryQueries>();
        services.AddHostedService<StagedPodFileCleanup>();
        return services;
    }
}

/// <summary>
/// Deletes proof-of-delivery files that were uploaded but never used in a delivery (abandoned or replaced captures)
/// once they are older than <see cref="DeliveryOptions.StagedFileRetentionHours"/>. Attached files are never touched.
/// </summary>
public sealed class StagedPodFileCleanup(IServiceScopeFactory scopes, IOptions<DeliveryOptions> options, TimeProvider time, ILogger<StagedPodFileCleanup> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromMinutes(30);
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(2);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // The first pass waits a little so start-up (and database creation in Development) is not competed with.
        using var timer = new PeriodicTimer(Interval, time);
        try { await Task.Delay(FirstRunDelay, time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        do
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Staged proof-of-delivery file cleanup failed; it will run again in {Interval}.", Interval); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One cleanup pass. Returns the number of files removed.</summary>
    public async Task<int> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var storage = scope.ServiceProvider.GetRequiredService<IFileStorage>();
        var cutoff = time.GetUtcNow().UtcDateTime.AddHours(-options.Value.StagedFileRetentionHours);
        var removed = 0;
        while (true)
        {
            var batch = await db.ProofOfDeliveryFiles.Where(f => f.ProofOfDeliveryId == null && f.UploadedUtc < cutoff)
                .OrderBy(f => f.UploadedUtc).Take(100).ToListAsync(ct);
            if (batch.Count == 0) break;
            // Delete the row first: a file without a row is harmless, a row without its file would be a broken reference.
            db.ProofOfDeliveryFiles.RemoveRange(batch);
            await db.SaveChangesAsync(ct);
            foreach (var f in batch)
            {
                try { await storage.DeleteAsync(f.StorageKey, ct); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "Could not delete staged file {Key}", f.StorageKey); }
            }
            removed += batch.Count;
            db.ChangeTracker.Clear();
        }
        if (removed > 0) log.LogInformation("Removed {Count} unused proof-of-delivery file(s)", removed);
        return removed;
    }
}
