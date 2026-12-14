namespace CourierTracking.Web.Services;

/// <summary>
/// Browser security headers for every Web response.
/// <para>
/// The Content-Security-Policy allows scripts only from this site (no inline script, no eval), so injected markup
/// cannot run code. Blazor Server needs only <c>'self'</c>: the page loads <c>blazor.web.js</c> and <c>portal.js</c>
/// from this origin and talks to the circuit over a same-origin WebSocket. Inline <em>style attributes</em> are
/// allowed because components set widths and positions with them (charts, progress bars); styles cannot run script.
/// </para>
/// <para>Override the policy with <c>Security:ContentSecurityPolicy</c> (for example to add a CDN); leave it unset to use the default.</para>
/// </summary>
public static class SecurityHeaders
{
    public const string DefaultPolicy =
        "default-src 'self'; " +
        "script-src 'self'; " +
        "style-src 'self' 'unsafe-inline'; " +
        "img-src 'self' data: blob:; " +
        "font-src 'self'; " +
        "connect-src 'self'; " +
        "object-src 'none'; " +
        "base-uri 'self'; " +
        "form-action 'self'; " +
        "frame-ancestors 'none'";

    /// <summary>Camera access stays available to this site for delivery photos; everything else a courier site never needs is off.</summary>
    public const string PermissionsPolicy =
        "camera=(self), microphone=(), geolocation=(), payment=(), usb=(), serial=(), bluetooth=(), interest-cohort=()";

    public static IApplicationBuilder UseCourierSecurityHeaders(this IApplicationBuilder app, IConfiguration configuration)
    {
        var policy = configuration["Security:ContentSecurityPolicy"];
        if (string.IsNullOrWhiteSpace(policy)) policy = DefaultPolicy;
        return app.Use((context, next) =>
        {
            context.Response.OnStarting(() =>
            {
                var headers = context.Response.Headers;
                headers.ContentSecurityPolicy = policy;
                headers.XContentTypeOptions = "nosniff";
                headers.XFrameOptions = "DENY";
                headers["Referrer-Policy"] = "strict-origin-when-cross-origin";
                headers["Permissions-Policy"] = PermissionsPolicy;
                headers["Cross-Origin-Opener-Policy"] = "same-origin";
                // Signed-in pages and the sign-in form must not be kept by shared or browser caches. Responses that set
                // their own caching (fingerprinted static assets) keep it.
                if (context.Request.Path.StartsWithSegments("/login")
                    || (context.User.Identity?.IsAuthenticated == true && !headers.ContainsKey("Cache-Control")))
                    headers.CacheControl = "no-store";
                return Task.CompletedTask;
            });
            return next(context);
        });
    }
}
