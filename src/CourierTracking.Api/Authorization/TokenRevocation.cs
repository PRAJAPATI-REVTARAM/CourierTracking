using System.Security.Claims;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;

namespace CourierTracking.Api.Authorization;

/// <summary>
/// Rejects staff JWTs whose account has been locked, deleted, or had its security stamp changed (role/branch change,
/// password reset, lock). The Web host puts the stamp in the <see cref="StampClaim"/> claim at sign-in. Results are cached
/// for <see cref="CacheFor"/>, so a revocation takes effect within that time without a database query on every request.
/// </summary>
public sealed class TokenRevocation(IDbContextFactory<AppDbContext> dbFactory, IMemoryCache cache)
{
    public const string StampClaim = "ct_sstamp";
    public const string ServiceRole = "TrackingRelay";
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public async Task<bool> IsCurrentAsync(ClaimsPrincipal principal, CancellationToken ct)
    {
        // The tracking relay is a service identity, not a user; it can only follow public tracking updates.
        if (principal.IsInRole(ServiceRole)) return true;

        var userId = principal.FindFirstValue(ClaimTypes.NameIdentifier);
        var stamp = principal.FindFirstValue(StampClaim);
        if (string.IsNullOrEmpty(userId) || string.IsNullOrEmpty(stamp)) return false;

        var state = await cache.GetOrCreateAsync($"token-state:{userId}", async entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = CacheFor;
            await using var db = await dbFactory.CreateDbContextAsync(ct);
            return await db.Users.AsNoTracking().Where(u => u.Id == userId)
                .Select(u => new UserState(u.SecurityStamp, u.LockoutEnd)).SingleOrDefaultAsync(ct);
        });

        return state is not null && state.SecurityStamp == stamp && !(state.LockoutEnd > DateTimeOffset.UtcNow);
    }

    /// <summary>Forgets the cached state so the next request re-reads it (used right after this API changes an account).</summary>
    public void Forget(string userId) => cache.Remove($"token-state:{userId}");

    private sealed record UserState(string? SecurityStamp, DateTimeOffset? LockoutEnd);
}
