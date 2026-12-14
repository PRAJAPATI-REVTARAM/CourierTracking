using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using Microsoft.IdentityModel.Tokens;

namespace CourierTracking.Web.Services;

/// <summary>
/// Issues the short-lived JWTs the Web host presents to CourierTracking.Api.
/// Signing settings (<c>Jwt:SigningKey</c>, <c>Jwt:Issuer</c>, <c>Jwt:Audience</c>) must match the API.
/// </summary>
public sealed class ApiTokenFactory(IConfiguration configuration)
{
    /// <summary>Role recognised by the API tracking hub for the Web server's shared relay connection.</summary>
    public const string TrackingRelayRole = "TrackingRelay";

    /// <summary>Claim carrying the user's Identity security stamp; the API refuses the token once the stamp changes.</summary>
    public const string SecurityStampClaim = "ct_sstamp";

    /// <summary>Marks a token whose account must set up two-step verification first: the API then allows only /api/v1/me endpoints.</summary>
    public const string MfaSetupRequiredClaim = "ct_mfa_setup";

    public string CreateUserToken(string userId, string userName, IEnumerable<string> roles, string securityStamp, TimeSpan lifetime, bool mfaSetupRequired = false)
    {
        var claims = new List<Claim>
        {
            new(JwtRegisteredClaimNames.Sub, userId),
            new(ClaimTypes.Name, userName),
            new(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
            new(SecurityStampClaim, securityStamp),
        };
        claims.AddRange(roles.Select(role => new Claim(ClaimTypes.Role, role)));
        if (mfaSetupRequired) claims.Add(new Claim(MfaSetupRequiredClaim, "true"));
        return Write(claims, lifetime);
    }

    /// <summary>Service identity for the live tracking relay. Grants nothing beyond following public tracking updates.</summary>
    public string CreateTrackingRelayToken() => Write(
    [
        new Claim(JwtRegisteredClaimNames.Sub, "courier-web-tracking-relay"),
        new Claim(ClaimTypes.Name, "courier-web-tracking-relay"),
        new Claim(JwtRegisteredClaimNames.Jti, Guid.NewGuid().ToString("N")),
        new Claim(ClaimTypes.Role, TrackingRelayRole),
    ], TimeSpan.FromHours(1));

    private string Write(IEnumerable<Claim> claims, TimeSpan lifetime)
    {
        var key = configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is required.");
        var issuer = configuration["Jwt:Issuer"] ?? "CourierTracking.Web";
        var audience = configuration["Jwt:Audience"] ?? "CourierTracking.Api";
        var credentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(key)), SecurityAlgorithms.HmacSha256);
        var now = DateTime.UtcNow;
        var token = new JwtSecurityToken(issuer, audience, claims, now.AddSeconds(-5), now.Add(lifetime), credentials);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }
}
