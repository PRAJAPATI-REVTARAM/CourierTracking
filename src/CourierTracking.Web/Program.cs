using CourierTracking.Infrastructure.Security;
using CourierTracking.Infrastructure.Observability;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using CourierTracking.Web.Components;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Serilog;
using Microsoft.AspNetCore.HttpOverrides;
using Microsoft.AspNetCore.HttpsPolicy;
using CourierTracking.Infrastructure.Persistence;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using System.Net;
using System.Security.Claims;
using System.Text;
using Refit;
using Microsoft.AspNetCore.Components.Authorization;
using CourierTracking.Contracts.Api;
using CourierTracking.Web;
var builder=WebApplication.CreateBuilder(args);
var jwtSigningKey=builder.Configuration["Jwt:SigningKey"] ?? throw new InvalidOperationException("Jwt:SigningKey is required.");
if(Encoding.UTF8.GetByteCount(jwtSigningKey)<32 || (!builder.Environment.IsDevelopment() && jwtSigningKey.StartsWith("CHANGE-THIS-DEV-ONLY",StringComparison.Ordinal))) throw new InvalidOperationException("Configure a unique Jwt:SigningKey of at least 32 bytes for this environment.");
builder.Services.AddRazorComponents().AddInteractiveServerComponents();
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
builder.Services.AddCourierTelemetry(builder.Configuration, "CourierTracking.Web",
    tracing: t => t.AddAspNetCoreInstrumentation(o => o.Filter = http => !http.Request.Path.StartsWithSegments("/health"))
                   .AddSource("Microsoft.AspNetCore.SignalR.Server"),
    metrics: m => m.AddAspNetCoreInstrumentation());
builder.Services.AddCourierDatabase(builder.Configuration);
builder.Services.AddCourierHealthChecks();
builder.Services.AddIdentity<AppUser,IdentityRole>(o=>{o.Password.RequiredLength=12;o.Lockout.MaxFailedAccessAttempts=5;o.User.RequireUniqueEmail=true;}).AddEntityFrameworkStores<AppDbContext>().AddDefaultTokenProviders();
// Phase 9: two-step verification and the audit actor (signed-in user, client IP, trace id) for sign-in events.
builder.Services.AddCourierMfa(builder.Configuration);
builder.Services.AddHttpContextAccessor();
builder.Services.AddSingleton<CourierTracking.Infrastructure.Auditing.IAuditActorAccessor,WebAuditActorAccessor>();
builder.Services.ConfigureApplicationCookie(o=>{o.LoginPath="/login";o.AccessDeniedPath="/access-denied";o.Cookie.HttpOnly=true;o.Cookie.SecurePolicy=CookieSecurePolicy.Always;o.Cookie.SameSite=SameSiteMode.Lax;
    // Same lifetime as the API token minted at sign-in: a longer or sliding cookie would outlive the token and leave a signed-in user whose API calls fail.
    o.ExpireTimeSpan=TimeSpan.FromHours(8);o.SlidingExpiration=false;});
// Locking an account or changing its role/branch updates its security stamp; re-check the sign-in cookie every few minutes.
// The validator rebuilds the principal from the database, which would drop the API token claim added at sign-in, so it is
// carried over explicitly. (Without this, staff API calls failed once the cookie was first re-validated, 30 minutes by default.)
builder.Services.Configure<SecurityStampValidatorOptions>(o=>
{
    o.ValidationInterval=TimeSpan.FromMinutes(2);
    o.OnRefreshingPrincipal=context=>
    {
        if(context.NewPrincipal?.Identity is not ClaimsIdentity identity) return Task.CompletedTask;
        foreach(var type in new[]{StaffSignInEndpoints.ApiTokenClaim,PortalClaims.DisplayName,PortalClaims.MfaSetupRequired})
        {
            var claim=context.CurrentPrincipal?.FindFirst(type);
            if(claim is not null && identity.FindFirst(type) is null) identity.AddClaim(new Claim(claim.Type,claim.Value,claim.ValueType));
        }
        return Task.CompletedTask;
    };
});
builder.Services.AddAuthorization();builder.Services.AddCascadingAuthenticationState();
// Use an explicit DelegatingHandler so the outgoing header is always exactly
// "Authorization: Bearer <JWT>". The handler is scoped to the Blazor circuit,
// allowing it to read the authenticated circuit principal (not a transient
// IHttpClientFactory handler scope).
builder.Services.AddScoped<CourierApiAuthorizationHandler>();
builder.Services.AddScoped<ICourierApi>(sp =>
{
    var handler = sp.GetRequiredService<CourierApiAuthorizationHandler>();
    handler.InnerHandler = new HttpClientHandler();
    var client = new HttpClient(handler)
    {
        BaseAddress = new Uri(builder.Configuration["Api:BaseUrl"] ?? "https://localhost:7282")
    };
    return RestService.For<ICourierApi>(client);
});
builder.Services.AddAntiforgery();
// Phase 9: key ring in SQL Server so sign-ins and forms survive restarts and work across instances.
builder.Services.AddCourierDataProtection(builder.Configuration, "CourierTracking.Web");
builder.Services.Configure<HstsOptions>(o=>{o.MaxAge=TimeSpan.FromDays(365);o.IncludeSubDomains=true;});
builder.WebHost.ConfigureKestrel(o=>o.AddServerHeader=false);
builder.Services.AddScoped<DatabaseBootstrapper>();
builder.Services.AddLoginRateLimit(builder.Configuration);
builder.Services.AddScoped<ToastService>();
builder.Services.AddScoped<CityDirectory>();
builder.Services.TryAddSingleton(TimeProvider.System);

// Phase 4 — public tracking website.
var apiBaseUrl = new Uri(builder.Configuration["Api:BaseUrl"] ?? "https://localhost:7282");
builder.Services.AddSingleton<ApiTokenFactory>();
builder.Services.Configure<PublicSiteOptions>(builder.Configuration.GetSection(PublicSiteOptions.SectionName));
builder.Services.AddSingleton<TrackingTimeFormatter>();
// Anonymous client: deliberately NOT wired to CourierApiAuthorizationHandler, which requires a signed-in user.
builder.Services.AddRefitClient<IPublicTrackingApi>()
    .ConfigureHttpClient(c => { c.BaseAddress = apiBaseUrl; c.Timeout = TimeSpan.FromSeconds(10); });
builder.Services.AddScoped<PublicTrackingClient>();
builder.Services.AddSingleton<TrackingLiveUpdates>();
// Phase 6 — proof-of-delivery images are fetched server-side with the signed-in user's API token (never a public URL).
builder.Services.AddHttpClient(PodFileProxy.ClientName, c => { c.BaseAddress = apiBaseUrl; c.Timeout = TimeSpan.FromSeconds(30); });
// Behind a reverse proxy, list its addresses in ReverseProxy:KnownProxies so the visitor IP
// (used for API rate limiting) is taken from X-Forwarded-For. Loopback is trusted by default.
builder.Services.Configure<ForwardedHeadersOptions>(o =>
{
    o.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
    foreach (var proxy in builder.Configuration.GetSection("ReverseProxy:KnownProxies").Get<string[]>() ?? [])
        if (IPAddress.TryParse(proxy, out var address)) o.KnownProxies.Add(address);
});

var app=builder.Build();
ApiProblem.Log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("CourierTracking.Web.Portal");
app.UseForwardedHeaders();
app.UseCourierSecurityHeaders(app.Configuration);
app.UseSerilogRequestLogging();
if(!app.Environment.IsDevelopment()){app.UseExceptionHandler("/error");app.UseHsts();}
// Ask supporting browsers for their light/dark setting, so a "system" theme is rendered correctly on the first response.
app.Use((ctx,next)=>{ctx.Response.Headers["Accept-CH"]=ThemePreference.SchemeHint;ctx.Response.Headers.Append("Vary",ThemePreference.SchemeHint);return next(ctx);});
app.UseHttpsRedirection();app.UseRouting();app.UseRateLimiter();app.UseAuthentication();app.UseAuthorization();app.UseAntiforgery();
// Staff sign-in (password, then authenticator code when enabled) and sign-out; see Services/StaffSignInEndpoints.cs.
app.MapStaffSignIn();
app.MapGet("/portal/pod-files/{shipmentId:guid}/{fileId:guid}", PodFileProxy.GetAsync).RequireAuthorization();
// Schema and reference data, in every environment. Migrations are applied automatically only when
// Database:ApplyMigrationsOnStartup is true (the Development default); otherwise startup stops if the schema is behind.
try
{
    using var scope=app.Services.CreateScope();
    var bootstrap=scope.ServiceProvider.GetRequiredService<DatabaseBootstrapper>();
    await bootstrap.MigrateAsync(app.Configuration.GetValue("Database:ApplyMigrationsOnStartup",app.Environment.IsDevelopment()));
    await bootstrap.SeedReferenceDataAsync();
    await bootstrap.EnsureAdministratorAsync(app.Configuration["COURIER_ADMIN_EMAIL"],app.Configuration["COURIER_ADMIN_PASSWORD"]);
}
catch(InvalidOperationException ex)
{
    // Schema behind, legacy database or invalid administrator settings: say what to do and stop, without a stack trace.
    app.Logger.LogCritical("Startup stopped: {Reason}",ex.Message);
    await app.DisposeAsync();
    Environment.ExitCode=1;
    return;
}
if (app.Environment.IsDevelopment())
{
    // Demo data is not audited.
    using var noAudit=CourierTracking.Infrastructure.Auditing.AuditSuppression.Begin();
    using var scope=app.Services.CreateScope();
    var db=scope.ServiceProvider.GetRequiredService<AppDbContext>();
    var users=scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
    // Demo identities and records are created only in Development. Change passwords before using beyond a local demo.
    var gurugram=await db.Branches.SingleOrDefaultAsync(x=>x.Code=="GGN-HQ");
    if(gurugram is null){gurugram=new Branch{Code="GGN-HQ",Name="Gurugram Head Office",City="Gurugram",Address="Sector 44, Gurugram"};db.Branches.Add(gurugram);}
    var churu=await db.Branches.SingleOrDefaultAsync(x=>x.Code=="CHU-01");
    if(churu is null){churu=new Branch{Code="CHU-01",Name="Churu Branch",City="Churu",Address="Main Market, Churu"};db.Branches.Add(churu);}
    await db.SaveChangesAsync();
    gurugram.CityId = await db.Cities.Where(x => x.Name == "Gurugram" && x.State.Code == "HR").Select(x => (Guid?)x.Id).SingleOrDefaultAsync();
    churu.CityId = await db.Cities.Where(x => x.Name == "Churu" && x.State.Code == "RJ").Select(x => (Guid?)x.Id).SingleOrDefaultAsync();
    await db.SaveChangesAsync();
    await EnsureUser(users,"admin@courier.local","Admin@12345!","Demo Administrator",null,"Admin");
    await EnsureUser(users,"manager.ggn@courier.local","Manager@12345!","Gurugram Branch Manager",gurugram.Id,"BranchManager");
    await EnsureUser(users,"staff.ggn@courier.local","Staff@12345!","Gurugram Pickup Staff",gurugram.Id,"Staff");
    await EnsureUser(users,"agent.ggn@courier.local","Agent@12345!","Gurugram Delivery Agent",gurugram.Id,"DeliveryAgent");
    await EnsureUser(users,"staff.churu@courier.local","Staff@12345!","Churu Branch Staff",churu.Id,"Staff");
    await EnsureUser(users,"manager.churu@courier.local","Manager@12345!","Churu Branch Manager",churu.Id,"BranchManager");
    await EnsureUser(users,"agent.churu@courier.local","Agent@12345!","Churu Delivery Agent",churu.Id,"DeliveryAgent");

    var jaipur=await db.Branches.SingleOrDefaultAsync(x=>x.Code=="JPR-HUB");
    if(jaipur is null){jaipur=new Branch{Code="JPR-HUB",Name="Jaipur Sorting Hub",City="Jaipur",Address="Plot 9, Sitapura Industrial Area",Type=BranchType.Hub,OperatingHours="24×7",CityId=await db.Cities.Where(x=>x.Name=="Jaipur"&&x.State.Code=="RJ").Select(x=>(Guid?)x.Id).SingleOrDefaultAsync()};db.Branches.Add(jaipur);await db.SaveChangesAsync();}
    await EnsureUser(users,"manager.jpr@courier.local","Manager@12345!","Jaipur Hub Manager",jaipur.Id,"BranchManager");
    gurugram.Type=BranchType.HeadOffice;gurugram.OperatingHours??="Mon–Sat 09:00–20:00";gurugram.PostalCode??="122003";
    churu.OperatingHours??="Mon–Sat 10:00–18:00";churu.PostalCode??="331001";
    await db.SaveChangesAsync();

    async Task<string> Id(string email)=>(await users.FindByEmailAsync(email))!.Id;
    var people=new SeedPeople(await Id("admin@courier.local"),await Id("manager.ggn@courier.local"),await Id("staff.ggn@courier.local"),await Id("agent.ggn@courier.local"),
        await Id("manager.churu@courier.local"),await Id("agent.churu@courier.local"),await Id("manager.jpr@courier.local"));
    if(!await db.Shipments.AnyAsync()) await DevelopmentShipmentSeed.SeedAsync(db,[gurugram,churu,jaipur],people);
    await DevelopmentBillingSeed.SeedAsync(db,people.Admin);
    // Older months for the dashboard's twelve-month charts; each runs once.
    await DevelopmentShipmentSeed.SeedHistoryAsync(db,[gurugram,churu,jaipur],people);
    await DevelopmentBillingSeed.SeedHistoryAsync(db,people.Admin);
}
app.MapHealthChecks("/health", new HealthCheckOptions { Predicate = _ => false });       // liveness: process is up
app.MapHealthChecks("/health/live", new HealthCheckOptions { Predicate = _ => false });
app.MapHealthChecks("/health/ready", new HealthCheckOptions { Predicate = c => c.Tags.Contains("ready") }); // database answers
// Static files (wwwroot and the framework's blazor.web.js) come from the build's static asset manifest: compressed,
// fingerprinted and cached. UseStaticFiles alone worked in Development but served no blazor.web.js from a published build.
app.MapStaticAssets();
app.MapRazorComponents<App>().WithStaticAssets().AddInteractiveServerRenderMode();
app.Run();

static async Task EnsureUser(UserManager<AppUser> users,string email,string password,string displayName,Guid? branchId,string role)
{
    var user=await users.FindByEmailAsync(email);
    if(user is null)
    {
        user=new AppUser{UserName=email,Email=email,EmailConfirmed=true,DisplayName=displayName,BranchId=branchId};
        var created=await users.CreateAsync(user,password);
        if(!created.Succeeded) throw new InvalidOperationException($"Demo user {email} could not be created: "+string.Join("; ",created.Errors.Select(x=>x.Description)));
    }
    if(!await users.IsInRoleAsync(user,role))
    {
        var assigned=await users.AddToRoleAsync(user,role);
        if(!assigned.Succeeded) throw new InvalidOperationException($"Role {role} could not be assigned to {email}.");
    }
}
