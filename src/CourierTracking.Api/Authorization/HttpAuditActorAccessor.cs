using System.Diagnostics;
using System.Security.Claims;
using CourierTracking.Infrastructure.Auditing;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Authorization.Policy;
using CourierTracking.Contracts.Api;

namespace CourierTracking.Api.Authorization;

/// <summary>The audit actor for API requests: the signed-in account, the client IP (after forwarded headers) and the trace id.</summary>
public sealed class HttpAuditActorAccessor(IHttpContextAccessor http) : IAuditActorAccessor
{
    public AuditActor Current
    {
        get
        {
            var context = http.HttpContext;
            if (context is null) return AuditActor.System; // background services
            var user = context.User;
            var signedIn = user.Identity?.IsAuthenticated == true && !user.IsInRole(TokenRevocation.ServiceRole);
            return new AuditActor(
                signedIn ? user.FindFirstValue(ClaimTypes.NameIdentifier) : null,
                signedIn ? user.FindFirstValue(ClaimTypes.Name) : null,
                context.Connection.RemoteIpAddress?.ToString(),
                Activity.Current?.TraceId.ToString() ?? context.TraceIdentifier);
        }
    }
}

/// <summary>Records refused requests (403) from signed-in callers: repeated refusals can mean probing for data outside one's role.</summary>
public sealed class AuditingAuthorizationResultHandler : IAuthorizationMiddlewareResultHandler
{
    private readonly AuthorizationMiddlewareResultHandler inner = new();

    public async Task HandleAsync(RequestDelegate next, HttpContext context, AuthorizationPolicy policy, PolicyAuthorizationResult authorizeResult)
    {
        if (authorizeResult.Forbidden && context.User.Identity?.IsAuthenticated == true)
            await context.RequestServices.GetRequiredService<AuditTrail>().SecurityAsync(AuditActions.AccessDenied, null, null,
                $"{context.Request.Method} {context.Request.Path}", ct: context.RequestAborted);
        await inner.HandleAsync(next, context, policy, authorizeResult);
    }
}
