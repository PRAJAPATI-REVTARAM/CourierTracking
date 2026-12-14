using CourierTracking.Infrastructure.Security;
using CourierTracking.Infrastructure.Observability;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using System.Globalization;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Threading.RateLimiting;
using CourierTracking.Api.Authorization;
using CourierTracking.Api.Endpoints;
using CourierTracking.Api.Middleware;
using CourierTracking.Api.Tracking;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Delivery;
using CourierTracking.Infrastructure.Identity;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.IdentityModel.Tokens;
using Serilog;

var builder = WebApplication.CreateBuilder(args);
// Structured logging. Levels and sinks come from the "Serilog" configuration section.
// Console output is one JSON object per line when Logging:Json is true (containers, log collectors), otherwise text.
// Either way each line carries the trace id that error responses and audit log rows show, so a report can be followed
// across the Web app, the API and the database. Further sinks can be added under Serilog:WriteTo.
var jsonLogs = builder.Configuration.GetValue<bool>("Logging:Json");
builder.Services.AddSerilog((services, log) =>
{
    log.ReadFrom.Configuration(builder.Configuration).ReadFrom.Services(services);
    if (jsonLogs) log.WriteTo.Console(new Serilog.Formatting.Compact.RenderedCompactJsonFormatter());
    else log.WriteTo.Console(outputTemplate: "[{Timestamp:HH:mm:ss} {Level:u3}] {SourceContext}: {Message:lj} {TraceId}{NewLine}{Exception}");
});
// Traces and metrics over OTLP, only when OTEL_EXPORTER_OTLP_ENDPOINT (or OpenTelemetry:OtlpEndpoint) is set.
builder.Services.AddCourierTelemetry(builder.Configuration, "CourierTracking.Api",
    tracing: t => t.AddAspNetCoreInstrumentation(o => o.Filter = http => !http.Request.Path.StartsWithSegments("/health"))
                   .AddSource("Microsoft.AspNetCore.SignalR.Server"),
    metrics: m => m.AddAspNetCoreInstrumentation());
builder.Services.AddCourierDatabase(builder.Configuration);
builder.Services.AddCourierHealthChecks();
// Key ring in SQL Server (DataProtectionKeys), so it survives container replacement; see DataProtectionSetup.
builder.Services.AddCourierDataProtection(builder.Configuration, "CourierTracking.Api");
// Same password and lockout policy as the Web host, so accounts created through the API meet the sign-in rules.
builder.Services.AddIdentityCore<AppUser>(o =>
    {
        o.User.RequireUniqueEmail = true;
        o.Password.RequiredLength = 12;
        o.Lockout.MaxFailedAccessAttempts = 5;
        o.Lockout.AllowedForNewUsers = true;
    })
    .AddRoles<IdentityRole>().AddEntityFrameworkStores<AppDbContext>().AddSignInManager()
    // Authenticator-app codes for two-step verification (Phase 9).
    .AddTokenProvider<AuthenticatorTokenProvider<AppUser>>(TokenOptions.DefaultAuthenticatorProvider);
builder.Services.AddCourierMfa(builder.Configuration);
// Phase 9 audit log: actor = the signed-in account, client IP and trace id of the request.
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<CourierTracking.Infrastructure.Auditing.IAuditActorAccessor, HttpAuditActorAccessor>();
builder.Services.AddSingleton<Microsoft.AspNetCore.Authorization.IAuthorizationMiddlewareResultHandler, AuditingAuthorizationResultHandler>();

var jwtKey = builder.Configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is required.");
if (Encoding.UTF8.GetByteCount(jwtKey) < 32 || (!builder.Environment.IsDevelopment() && jwtKey.StartsWith("CHANGE-THIS-DEV-ONLY", StringComparison.Ordinal)))
    throw new InvalidOperationException("Configure a unique Jwt:SigningKey of at least 32 bytes for this environment.");
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme).AddJwtBearer(o =>
{
    o.TokenValidationParameters = new TokenValidationParameters
    {
        ValidateIssuer = true, ValidIssuer = builder.Configuration["Jwt:Issuer"],
        ValidateAudience = true, ValidAudience = builder.Configuration["Jwt:Audience"],
        ValidateIssuerSigningKey = true, IssuerSigningKey = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(jwtKey)),
        ValidateLifetime = true, ClockSkew = TimeSpan.FromSeconds(30),
        NameClaimType = ClaimTypes.Name, RoleClaimType = ClaimTypes.Role
    };
    o.Events = new JwtBearerEvents
    {
        OnAuthenticationFailed = context =>
        {
            var logger = context.HttpContext.RequestServices.GetRequiredService<ILoggerFactory>()
                .CreateLogger("CourierTracking.Api.Authentication");
            logger.LogWarning(context.Exception,
                "API JWT authentication failed for {Path}. Check token expiry and matching Jwt:SigningKey, Jwt:Issuer, and Jwt:Audience settings.",
                context.Request.Path);
            return Task.CompletedTask;
        },
        // A signature-valid token is still refused if the account was locked, deleted, or its access changed since sign-in.
        OnTokenValidated = async context =>
        {
            var revocation = context.HttpContext.RequestServices.GetRequiredService<TokenRevocation>();
            if (!await revocation.IsCurrentAsync(context.Principal!, context.HttpContext.RequestAborted))
                context.Fail("The account is locked or its access has changed. Sign in again.");
        },
    };
});
builder.Services.AddAuthorization(o => o.AddCourierPolicies());
builder.Services.AddSingleton<TokenRevocation>();
// Token sign-in for API clients (POST /api/v1/auth/login, /refresh, /logout).
builder.Services.AddOptions<ApiAuthOptions>().Bind(builder.Configuration.GetSection(ApiAuthOptions.SectionName)).ValidateDataAnnotations().ValidateOnStart();
builder.Services.TryAddSingleton(TimeProvider.System);
builder.Services.AddSingleton<ApiAccessTokenIssuer>();
builder.Services.AddScoped<ApiRefreshTokenStore>();
builder.Services.AddProblemDetails(); builder.Services.AddOpenApi();
builder.Services.AddExceptionHandler<ApiExceptionHandler>();

// Phase 5 — operations portal: business clock, shipment rules, validators, read models.
builder.Services.AddOperationsPortal(builder.Configuration);

// Phase 6 — delivery operations: pickup/delivery desks, manifests, attempts, delivery codes, private proof-of-delivery files.
builder.Services.AddDeliveryOperations(builder.Configuration);
builder.Services.AddSingleton<CourierTracking.Infrastructure.Persistence.ExpiredRecordCleanup>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<CourierTracking.Infrastructure.Persistence.ExpiredRecordCleanup>());

// Phase 7 — billing (pricing, invoices, payments, COD) and customer notifications (outbox, dispatcher, email/SMS providers).
builder.Services.AddBillingAndNotifications(builder.Configuration);

// Phase 4 — public tracking: use case, cache, per-client throttling, and SignalR live updates.
builder.Services.AddPublicTracking(builder.Configuration);
builder.Services.AddSignalR(o => o.MaximumReceiveMessageSize = 4 * 1024);
builder.Services.Replace(ServiceDescriptor.Scoped<ITrackingUpdateNotifier, SignalRTrackingUpdateNotifier>());

// The Blazor Web server calls the public tracking endpoint on behalf of visitors and forwards the
// visitor IP in X-Forwarded-For. It is honoured only from known proxies (loopback by default), so
// limits apply per visitor instead of throttling every visitor behind the Web server together.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor;
    foreach (var proxy in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        if (IPAddress.TryParse(proxy, out var address)) o.KnownProxies.Add(address);
});

builder.Services.AddRateLimiter(o =>
{
    o.RejectionStatusCode = StatusCodes.Status429TooManyRequests;
    // Limits new hub connections (the negotiate request) per client. Requests on an established connection —
    // long-polling polls and sends in particular — are not counted, or long-polling clients would be cut off.
    o.AddPolicy(TrackingRateLimits.HubPolicy, ctx =>
        ctx.Request.Path.Value?.EndsWith("/negotiate", StringComparison.OrdinalIgnoreCase) == true
            ? RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
                _ => new FixedWindowRateLimiterOptions { PermitLimit = 30, Window = TimeSpan.FromMinutes(1), QueueLimit = 0 })
            : RateLimitPartition.GetNoLimiter("hub-connection"));
    var authOptions = builder.Configuration.GetSection(ApiAuthOptions.SectionName).Get<ApiAuthOptions>() ?? new ApiAuthOptions();
    o.AddPolicy(AuthEndpoints.RateLimitPolicy, ctx => RateLimitPartition.GetFixedWindowLimiter(ctx.Connection.RemoteIpAddress?.ToString() ?? "unknown",
        _ => new FixedWindowRateLimiterOptions { PermitLimit = authOptions.AttemptsPerWindow, Window = TimeSpan.FromSeconds(authOptions.WindowSeconds), QueueLimit = 0 }));
    // Every signed-in caller (staff through the Web portal, or an API client) gets a per-account budget, so one
    // account or a runaway script cannot starve the others. Anonymous endpoints have their own policies above.
    var perMinute = Math.Max(1, builder.Configuration.GetValue("RateLimits:AuthenticatedRequestsPerMinute", 1200));
    o.GlobalLimiter = PartitionedRateLimiter.Create<HttpContext, string>(ctx =>
        // The Web server's tracking relay is one shared service connection for every public visitor: not limited per account.
        ctx.User.FindFirstValue(ClaimTypes.NameIdentifier) is { } userId && !ctx.User.IsInRole(TrackingHub.RelayRole)
            ? RateLimitPartition.GetSlidingWindowLimiter("user:" + userId, _ => new SlidingWindowRateLimiterOptions
                { PermitLimit = perMinute, Window = TimeSpan.FromMinutes(1), SegmentsPerWindow = 6, QueueLimit = 0 })
            : RateLimitPartition.GetNoLimiter("anonymous"));
    o.OnRejected = async (context, ct) =>
    {
        if (context.Lease.TryGetMetadata(MetadataName.RetryAfter, out var retryAfter))
            context.HttpContext.Response.Headers.RetryAfter = ((int)Math.Ceiling(retryAfter.TotalSeconds)).ToString(CultureInfo.InvariantCulture);
        await context.HttpContext.RequestServices.GetRequiredService<IProblemDetailsService>().TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = context.HttpContext,
            ProblemDetails = { Status = StatusCodes.Status429TooManyRequests, Title = "Too many requests", Detail = "Please wait before trying again." },
        });
    };
});

builder.Services.Configure<HstsOptions>(o => { o.MaxAge = TimeSpan.FromDays(365); o.IncludeSubDomains = true; });
builder.WebHost.ConfigureKestrel(o => o.AddServerHeader = false);

var app = builder.Build();
app.UseForwardedHeaders();
app.UseApiSecurityHeaders();
app.UseSerilogRequestLogging();
app.UseExceptionHandler();
if (!app.Environment.IsDevelopment()) app.UseHsts();
// The rate limiter runs after authentication so the global limit can be counted per account.
app.UseHttpsRedirection(); app.UseAuthentication(); app.UseMfaSetupGate(); app.UseRateLimiter(); app.UseAuthorization();
if (app.Environment.IsDevelopment()) app.MapOpenApi();

// Public, anonymous tracking: REST lookup + SignalR hub. Returns a public-safe DTO only.
app.MapPublicTrackingEndpoints();

// Token sign-in for API clients (anonymous, rate-limited).
app.MapAuthEndpoints();

// Authenticated operations API. Role policies are applied per endpoint; branch- and assignment-level
// isolation is enforced per request (OperatorScope).
app.MapGroup("/api/v1").RequireAuthorization()
    .MapShipmentEndpoints()
    .MapDeliveryEndpoints()
    .MapManifestEndpoints()
    .MapDashboardEndpoints()
    .MapBranchEndpoints()
    .MapStaffEndpoints()
    .MapLocationEndpoints()
    .MapBillingEndpoints()
    .MapNotificationEndpoints()
    .MapMeEndpoints()
    .MapAuditEndpoints()
    .MapReportEndpoints()
    .MapCustomerEndpoints();

app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });       // liveness: process is up
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }); // database answers
app.Run();

/// <summary>Exposed for WebApplicationFactory-based integration tests.</summary>
public partial class Program;
