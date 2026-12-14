using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Identity;

/// <summary>
/// A refresh token issued to an API client by POST /api/v1/auth/login. Only a SHA-256 hash of the token is stored.
/// Each refresh replaces the token with a new one in the same family; presenting a token that was already replaced
/// (a sign that it was copied) revokes the whole family.
/// </summary>
public sealed class ApiRefreshToken
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string UserId { get; set; } = "";
    public AppUser? User { get; set; }
    public byte[] TokenHash { get; set; } = [];
    public Guid FamilyId { get; set; }
    /// <summary>The account's security stamp when the family was started; a password reset, lock or role change invalidates the token.</summary>
    public string SecurityStamp { get; set; } = "";
    public DateTime CreatedUtc { get; set; }
    public DateTime ExpiresUtc { get; set; }
    public DateTime? RevokedUtc { get; set; }
    public Guid? ReplacedById { get; set; }
    public string? CreatedByIp { get; set; }

    internal static void Configure(ModelBuilder b) => b.Entity<ApiRefreshToken>(e =>
    {
        e.ToTable("ApiRefreshTokens");
        e.HasKey(x => x.Id);
        e.Property(x => x.UserId).HasMaxLength(450).IsRequired();
        e.Property(x => x.TokenHash).HasMaxLength(32).IsFixedLength().IsRequired();
        e.Property(x => x.SecurityStamp).HasMaxLength(256).IsRequired();
        e.Property(x => x.CreatedByIp).HasMaxLength(45);
        e.HasIndex(x => x.TokenHash).IsUnique();
        e.HasIndex(x => x.FamilyId);
        e.HasIndex(x => new { x.UserId, x.ExpiresUtc });
        // Deleting a user removes their refresh tokens; nothing else refers to them.
        e.HasOne(x => x.User).WithMany().HasForeignKey(x => x.UserId).OnDelete(DeleteBehavior.Cascade);
    });
}

/// <summary>Issues, rotates and revokes API refresh tokens.</summary>
public sealed class ApiRefreshTokenStore(AppDbContext db, TimeProvider clock)
{
    public sealed record Issued(string Token, DateTime ExpiresUtc);

    public enum RefreshFailure { None, Unknown, Expired, Reused, AccountChanged }

    public sealed record RefreshResult(RefreshFailure Failure, AppUser? User, Issued? Token);

    /// <summary>Starts a new token family for a successful sign-in, and clears the user's long-expired tokens.</summary>
    public async Task<Issued> IssueAsync(AppUser user, string securityStamp, TimeSpan lifetime, string? ip, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        await db.Set<ApiRefreshToken>().Where(t => t.UserId == user.Id && t.ExpiresUtc < now.AddDays(-1)).ExecuteDeleteAsync(ct);
        var (token, row) = Create(user.Id, Guid.NewGuid(), securityStamp, now, lifetime, ip);
        db.Add(row);
        await db.SaveChangesAsync(ct);
        return new Issued(token, row.ExpiresUtc);
    }

    /// <summary>
    /// Exchanges a refresh token for a new one. The account must still exist, be unlocked and have the same security stamp.
    /// The old token is revoked with a conditional update, so two concurrent refreshes with one token cannot both succeed.
    /// </summary>
    public async Task<RefreshResult> RotateAsync(string token, TimeSpan lifetime, string? ip, CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var hash = Hash(token);
        var current = await db.Set<ApiRefreshToken>().Include(t => t.User).SingleOrDefaultAsync(t => t.TokenHash == hash, ct);
        if (current is null) return new(RefreshFailure.Unknown, null, null);
        if (current.RevokedUtc is not null)
        {
            await RevokeFamilyAsync(current.FamilyId, now, ct);
            return new(RefreshFailure.Reused, current.User, null); // the account is returned for the audit entry only
        }
        if (current.ExpiresUtc <= now) return new(RefreshFailure.Expired, null, null);
        var user = current.User;
        if (user is null || user.SecurityStamp != current.SecurityStamp || user.LockoutEnd > clock.GetUtcNow())
        {
            await RevokeFamilyAsync(current.FamilyId, now, ct);
            return new(RefreshFailure.AccountChanged, null, null);
        }

        var (newToken, next) = Create(user.Id, current.FamilyId, current.SecurityStamp, now, lifetime, ip);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var won = await db.Set<ApiRefreshToken>().Where(t => t.Id == current.Id && t.RevokedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedUtc, now).SetProperty(t => t.ReplacedById, next.Id), ct);
        if (won == 0) return new(RefreshFailure.Reused, user, null); // another request used it first
        db.Add(next);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return new(RefreshFailure.None, user, new Issued(newToken, next.ExpiresUtc));
    }

    /// <summary>Signs a client out: revokes the token's whole family. Unknown tokens are ignored. Returns the token's account, if any.</summary>
    public async Task<AppUser?> RevokeAsync(string token, CancellationToken ct)
    {
        var hash = Hash(token);
        var row = await db.Set<ApiRefreshToken>().AsNoTracking().Where(t => t.TokenHash == hash)
            .Select(t => new { t.FamilyId, t.User }).SingleOrDefaultAsync(ct);
        if (row is null) return null;
        await RevokeFamilyAsync(row.FamilyId, clock.GetUtcNow().UtcDateTime, ct);
        return row.User;
    }

    private Task<int> RevokeFamilyAsync(Guid familyId, DateTime now, CancellationToken ct) =>
        db.Set<ApiRefreshToken>().Where(t => t.FamilyId == familyId && t.RevokedUtc == null)
            .ExecuteUpdateAsync(s => s.SetProperty(t => t.RevokedUtc, now), ct);

    private static (string Token, ApiRefreshToken Row) Create(string userId, Guid familyId, string stamp, DateTime now, TimeSpan lifetime, string? ip)
    {
        var token = Base64Url(RandomNumberGenerator.GetBytes(32));
        return (token, new ApiRefreshToken
        {
            UserId = userId, FamilyId = familyId, SecurityStamp = stamp, TokenHash = Hash(token),
            CreatedUtc = now, ExpiresUtc = now.Add(lifetime), CreatedByIp = ip,
        });
    }

    private static byte[] Hash(string token) => SHA256.HashData(Encoding.UTF8.GetBytes(token));

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');
}
