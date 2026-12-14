using System.Threading.RateLimiting;
using Microsoft.AspNetCore.RateLimiting;

namespace CourierTracking.Web.Services;

/// <summary>
/// Limits sign-in attempts per client IP. Account lockout (5 wrong passwords) protects one account; this stops one
/// client from trying many accounts. The client IP comes from X-Forwarded-For only behind ReverseProxy:KnownProxies.
/// </summary>
public static class LoginRateLimit
{
    public const string Policy = "login";

    public static IServiceCollection AddLoginRateLimit(this IServiceCollection services, IConfiguration configuration)
    {
        var permits = Math.Max(1, configuration.GetValue("Security:LoginAttemptsPerWindow", 10));
        var window = TimeSpan.FromSeconds(Math.Max(1, configuration.GetValue("Security:LoginWindowSeconds", 300)));
        return services.AddRateLimiter(o =>
        {
            o.AddPolicy(Policy, ctx => RateLimitPartition.GetFixedWindowLimiter(
                ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = permits, Window = window, QueueLimit = 0 }));
            // A browser form post: send the visitor back to the sign-in page with a message rather than a bare 429.
            o.OnRejected = (context, _) =>
            {
                context.HttpContext.Response.StatusCode = StatusCodes.Status303SeeOther;
                context.HttpContext.Response.Headers.Location = "/login?limited=1";
                return ValueTask.CompletedTask;
            };
        });
    }
}
