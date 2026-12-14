using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace CourierTracking.Infrastructure.FileStorage;

/// <summary>
/// Readiness check for the private proof-of-delivery folder: it must exist and accept a write. A missing mount or a
/// read-only volume otherwise shows up only when a delivery agent's photo upload fails. The response names no paths.
/// </summary>
public sealed class FileStorageHealthCheck(CourierTracking.Application.Common.IFileStorage files) : IHealthCheck
{
    public async Task<HealthCheckResult> CheckHealthAsync(HealthCheckContext context, CancellationToken cancellationToken = default)
    {
        if (files is not LocalFileStorage storage) return HealthCheckResult.Healthy("Not stored on local disk.");
        var probe = Path.Combine(storage.RootPath, $".health-{Guid.NewGuid():N}.tmp");
        try
        {
            Directory.CreateDirectory(storage.RootPath);
            await File.WriteAllBytesAsync(probe, [1], cancellationToken);
            File.Delete(probe);
            return HealthCheckResult.Healthy();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return new HealthCheckResult(context.Registration.FailureStatus, "Proof-of-delivery storage is not writable.", ex);
        }
    }
}
