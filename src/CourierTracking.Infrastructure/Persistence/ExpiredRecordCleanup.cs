using CourierTracking.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Persistence;

/// <summary>
/// Hourly removal of rows that have no use once expired: idempotency records (24 hours) and API refresh tokens more than a
/// day past their expiry. Audit log rows are never removed here; retention of the audit trail is a decision for the business.
/// </summary>
public sealed class ExpiredRecordCleanup(IServiceScopeFactory scopes, TimeProvider time, ILogger<ExpiredRecordCleanup> log) : BackgroundService
{
    private static readonly TimeSpan Interval = TimeSpan.FromHours(1);
    private static readonly TimeSpan FirstRunDelay = TimeSpan.FromMinutes(3);

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval, time);
        try { await Task.Delay(FirstRunDelay, time, stoppingToken); }
        catch (OperationCanceledException) { return; }
        do
        {
            try { await RunOnceAsync(stoppingToken); }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { return; }
            catch (Exception ex) { log.LogWarning(ex, "Expired record cleanup failed; it will run again in {Interval}.", Interval); }
        }
        while (await timer.WaitForNextTickAsync(stoppingToken));
    }

    /// <summary>One pass. Returns the number of idempotency records and refresh tokens removed.</summary>
    public async Task<(int Idempotency, int RefreshTokens)> RunOnceAsync(CancellationToken ct)
    {
        await using var scope = scopes.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var now = time.GetUtcNow().UtcDateTime;
        var keys = await db.IdempotencyRecords.Where(r => r.ExpiresUtc < now).ExecuteDeleteAsync(ct);
        var tokens = await db.Set<ApiRefreshToken>().Where(t => t.ExpiresUtc < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        if (keys + tokens > 0) log.LogInformation("Removed {Keys} expired idempotency record(s) and {Tokens} expired refresh token(s)", keys, tokens);
        return (keys, tokens);
    }
}
