using System.ComponentModel.DataAnnotations;
using System.Security.Claims;
using System.Text;
using Microsoft.Extensions.Options;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CourierTracking.Api.Authorization;

/// <summary>Lifetimes and limits for API client sign-in (section "ApiAuth").</summary>
public sealed class ApiAuthOptions
{
    public const string SectionName = "ApiAuth";

    [Range(5, 60)] public int AccessTokenMinutes { get; set; } = 15;
    [Range(1, 90)] public int RefreshTokenDays { get; set; } = 14;
    /// <summary>Sign-in and refresh requests allowed per client IP per window.</summary>
    [Range(1, 1000)] public int AttemptsPerWindow { get; set; } = 10;
    [Range(10, 3600)] public int WindowSeconds { get; set; } = 300;
}

/// <summary>
/// Issues access tokens for API clients. They carry the same claims as the tokens the Web host issues, including the
/// security stamp, so <see cref="TokenRevocation"/> refuses them as soon as the account is locked or its access changes.
/// </summary>
public sealed class ApiAccessTokenIssuer(IConfiguration configuration, IOptions<ApiAuthOptions> options, TimeProvider clock)
{
    public (string Token, DateTime ExpiresUtc) Create(string userId, string userName, IEnumerable<string> roles, string securityStamp)
    {
        var key = configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is required.");
        var now = clock.GetUtcNow().UtcDateTime;
        var expires = now.AddMinutes(options.Value.AccessTokenMinutes);
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(ClaimTypes.Name, userName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(TokenRevocation.StampClaim, securityStamp),
        };
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        var token = new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = configuration["Jwt:Issuer"],
            Audience = configuration["Jwt:Audience"],
            Subject = new ClaimsIdentity(claims),
            NotBefore = now.AddSeconds(-5),
            IssuedAt = now,
            Expires = expires,
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256),
        });
        return (token, expires);
    }
}
