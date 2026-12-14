namespace CourierTracking.Api.Middleware;

/// <summary>
/// Security headers for API responses. The API returns JSON and private files, never pages, so its
/// Content-Security-Policy forbids everything: a response opened directly in a browser cannot run script or be framed.
/// Responses to authenticated requests are marked <c>no-store</c> unless the endpoint chose its own caching,
/// so shipment, billing and staff data is not kept by browser or proxy caches.
/// </summary>
public static class ApiSecurityHeaders
{
    public const string Policy = "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

    public static IApplicationBuilder UseApiSecurityHeaders(this IApplicationBuilder app) => app.Use((context, next) =>
    {
        context.Response.OnStarting(() =>
        {
            var headers = context.Response.Headers;
            headers.XContentTypeOptions = "nosniff";
            headers.XFrameOptions = "DENY";
            headers["Referrer-Policy"] = "no-referrer";
            // The OpenAPI document (Development only) is JSON too; nothing the API serves needs to run in a browser.
            headers.ContentSecurityPolicy = Policy;
            if (!headers.ContainsKey("Cache-Control")
                && (context.Request.Headers.Authorization.Count > 0 || context.User.Identity?.IsAuthenticated == true))
                headers.CacheControl = "no-store";
            return Task.CompletedTask;
        });
        return next(context);
    });
}

/// <summary>
/// A portal token issued to an account that must set up two-step verification (Security:RequireMfaForRoles) works only
/// for the account's own /api/v1/me endpoints, where setup happens. Everything else is refused until the person signs in
/// again with a code.
/// </summary>
public static class MfaSetupGate
{
    public const string Claim = "ct_mfa_setup";

    public static IApplicationBuilder UseMfaSetupGate(this IApplicationBuilder app) => app.Use(async (context, next) =>
    {
        if (context.User.HasClaim(c => c.Type == Claim) && !context.Request.Path.StartsWithSegments("/api/v1/me"))
        {
            await Results.Problem("Set up two-step verification (Account security) before using the workspace.",
                statusCode: StatusCodes.Status403Forbidden, title: "Two-step verification required").ExecuteAsync(context);
            return;
        }
        await next(context);
    });
}
