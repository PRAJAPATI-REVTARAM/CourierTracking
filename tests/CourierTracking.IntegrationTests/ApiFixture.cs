using System.Net.Http.Headers;
using System.Security.Claims;
using System.Text;
using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection.Extensions;
using CourierTracking.Infrastructure;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.JsonWebTokens;
using Microsoft.IdentityModel.Tokens;

namespace CourierTracking.IntegrationTests;

/// <summary>
/// Hosts CourierTracking.Api in memory against a throwaway SQL Server database.
/// Set COURIER_TEST_SQL to a SQL Server connection string (database name is ignored), for example:
/// <c>Server=localhost,1433;User Id=sa;Password=...;TrustServerCertificate=True</c>.
/// Without it, the tests are reported as skipped.
/// </summary>
public class ApiFixture : IAsyncLifetime
{
    // Same development-only values as src/CourierTracking.Api/appsettings.json.
    private const string SigningKey = "CHANGE-THIS-DEV-ONLY-KEY-AT-LEAST-32-CHARS-2026";

    /// <summary>Password of every seeded test account.</summary>
    public const string Password = "Integration-Test-Pa55word!";

    private WebApplicationFactory<Program>? factory;
    private string? connectionString;

    public static string? ServerConnectionString => Environment.GetEnvironmentVariable("COURIER_TEST_SQL");
    public bool Available => factory is not null;
    public WebApplicationFactory<Program> Factory => factory ?? throw new InvalidOperationException("SQL Server not configured.");

    public Guid BranchId { get; private set; }
    public Guid OtherBranchId { get; private set; }
    public Guid OriginCityId { get; private set; }
    public Guid DestinationCityId { get; private set; }
    public string AdminId { get; private set; } = "";
    public string PickupStaffId { get; private set; } = "";
    public string DeliveryAgentId { get; private set; } = "";
    public string ManagerId { get; private set; } = "";
    public string OtherBranchStaffId { get; private set; } = "";
    public string OtherManagerId { get; private set; } = "";
    public string OtherAgentId { get; private set; } = "";

    /// <summary>Private proof-of-delivery storage for this test run (deleted afterwards).</summary>
    public string FileRoot { get; } = Path.Combine(Path.GetTempPath(), "courier-it-files-" + Guid.NewGuid().ToString("N"));

    /// <summary>Delivery codes "sent" during the run, newest last.</summary>
    public CapturingOtpSender OtpSender { get; } = new();

    /// <summary>Delivery:OtpMode for this fixture.</summary>
    protected virtual string OtpMode => "Disabled";

    /// <summary>Not-found allowance per client. High by default so unrelated tests do not throttle each other.</summary>
    protected virtual int MaxNotFoundPerWindow => 1000;

    /// <summary>API sign-in attempts per client per window. High by default so tests do not throttle each other.</summary>
    protected virtual int AuthAttemptsPerWindow => 1000;

    /// <summary>Extra configuration values for this fixture (applied after the defaults above).</summary>
    protected virtual IReadOnlyDictionary<string, string> ExtraSettings => new Dictionary<string, string>();

    /// <summary>Extra test service registrations, applied after the API's own (for example a failing notification provider).</summary>
    protected virtual void ConfigureExtraServices(IServiceCollection services) { }

    public void SkipIfUnavailable() =>
        Assert.SkipUnless(Available, "Set COURIER_TEST_SQL to a SQL Server connection string to run integration tests.");

    public async ValueTask InitializeAsync()
    {
        if (string.IsNullOrWhiteSpace(ServerConnectionString)) return;

        connectionString = new SqlConnectionStringBuilder(ServerConnectionString)
        {
            InitialCatalog = $"CourierTracking_IT_{Guid.NewGuid():N}",
        }.ConnectionString;

        factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.UseSetting("ConnectionStrings:CourierDb", connectionString);
            builder.UseSetting("PublicTracking:MaxNotFoundPerWindow", MaxNotFoundPerWindow.ToString());
            builder.UseSetting("PublicTracking:LookupsPerWindow", "1000");
            builder.UseSetting("FileStorage:RootPath", FileRoot);
            builder.UseSetting("Delivery:OtpMode", OtpMode);
            builder.UseSetting("ApiAuth:AttemptsPerWindow", AuthAttemptsPerWindow.ToString());
            foreach (var (key, value) in ExtraSettings) builder.UseSetting(key, value);
            builder.ConfigureTestServices(services =>
            {
                services.Replace(ServiceDescriptor.Singleton<IDeliveryOtpSender>(OtpSender));
                ConfigureExtraServices(services);
            });
        });

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        // The schema comes from the EF Core migrations, so every run also checks that they build a working database.
        await db.Database.MigrateAsync();
        await SeedAsync(scope.ServiceProvider, db);
    }

    private async Task SeedAsync(IServiceProvider services, AppDbContext db)
    {
        var india = new Country { Name = "India", Iso2Code = "IN" };
        var haryana = new State { Country = india, Name = "Haryana", Code = "HR" };
        var rajasthan = new State { Country = india, Name = "Rajasthan", Code = "RJ" };
        var gurugram = new City { State = haryana, Name = "Gurugram", PostalCode = "122001" };
        var jaipur = new City { State = rajasthan, Name = "Jaipur", PostalCode = "302001" };
        var branch = new Branch { Code = "GGN-IT", Name = "Gurugram Test Hub", City = "Gurugram, Haryana, India", Address = "Sector 44" };
        var other = new Branch { Code = "JPR-IT", Name = "Jaipur Test Branch", City = "Jaipur, Rajasthan, India", Address = "MI Road" };
        db.AddRange(india, haryana, rajasthan, gurugram, jaipur, branch, other);
        await db.SaveChangesAsync();
        branch.CityId = gurugram.Id;
        other.CityId = jaipur.Id;
        await db.SaveChangesAsync();
        (BranchId, OtherBranchId, OriginCityId, DestinationCityId) = (branch.Id, other.Id, gurugram.Id, jaipur.Id);

        var roles = services.GetRequiredService<RoleManager<IdentityRole>>();
        foreach (var role in new[] { "Admin", "BranchManager", "Staff", "DeliveryAgent" })
            await roles.CreateAsync(new IdentityRole(role));

        var users = services.GetRequiredService<UserManager<AppUser>>();
        AdminId = await CreateUserAsync(users, "admin.it@courier.test", "Test Admin", null, "Admin");
        PickupStaffId = await CreateUserAsync(users, "staff.it@courier.test", "Test Pickup Staff", branch.Id, "Staff");
        DeliveryAgentId = await CreateUserAsync(users, "agent.it@courier.test", "Test Delivery Agent", branch.Id, "DeliveryAgent");
        ManagerId = await CreateUserAsync(users, "manager.it@courier.test", "Test Branch Manager", branch.Id, "BranchManager");
        OtherBranchStaffId = await CreateUserAsync(users, "staff.jpr@courier.test", "Jaipur Staff", other.Id, "Staff");
        OtherManagerId = await CreateUserAsync(users, "manager.jpr@courier.test", "Jaipur Manager", other.Id, "BranchManager");
        OtherAgentId = await CreateUserAsync(users, "agent.jpr@courier.test", "Jaipur Agent", other.Id, "DeliveryAgent");
    }

    private static async Task<string> CreateUserAsync(UserManager<AppUser> users, string email, string name, Guid? branchId, string role)
    {
        var user = new AppUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = name, BranchId = branchId };
        var created = await users.CreateAsync(user, Password);
        Assert.True(created.Succeeded, string.Join("; ", created.Errors.Select(e => e.Description)));
        await users.AddToRoleAsync(user, role);
        return user.Id;
    }

    /// <summary>Anonymous client, as a public customer would call the API.</summary>
    public HttpClient CreatePublicClient() => Factory.CreateClient();

    /// <summary>Client authenticated with a JWT equivalent to the one the Web host issues at sign-in (including the security stamp).</summary>
    public HttpClient CreateStaffClient(string userId, params string[] roles)
    {
        var client = Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", CreateToken(userId, SecurityStamp(userId), roles));
        return client;
    }

    public string SecurityStamp(string userId)
    {
        using var scope = Factory.Services.CreateScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var user = users.FindByIdAsync(userId).GetAwaiter().GetResult() ?? throw new InvalidOperationException($"No user {userId}");
        return users.GetSecurityStampAsync(user).GetAwaiter().GetResult();
    }

    public static string CreateToken(string subject, string? securityStamp, params string[] roles)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, subject), new(ClaimTypes.Name, subject) };
        if (securityStamp is not null) claims.Add(new Claim("ct_sstamp", securityStamp));
        claims.AddRange(roles.Select(r => new Claim(ClaimTypes.Role, r)));
        return new JsonWebTokenHandler().CreateToken(new SecurityTokenDescriptor
        {
            Issuer = "CourierTracking.Web",
            Audience = "CourierTracking.Api",
            Subject = new ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(30),
            SigningCredentials = new SigningCredentials(new SymmetricSecurityKey(Encoding.UTF8.GetBytes(SigningKey)), SecurityAlgorithms.HmacSha256),
        });
    }

    /// <summary>A complete, valid booking form between the seeded cities.</summary>
    public ShipmentFormRequest ShipmentForm(string sender = "Asha Kapoor", string receiver = "Vikram Rao", Guid? branchId = null,
        string paymentMode = "Prepaid", decimal cod = 0m, DateOnly? expected = null) => new(
        "Parcel", "Express", "Surface", "PO-7781", expected, branchId ?? BranchId, OriginCityId, DestinationCityId,
        new ContactDto(sender, "Kapoor Textiles", "+91 98100 12345", "asha@example.com", "12 MG Road", "Sector 14", "122001"),
        new ContactDto(receiver, null, "9829012345", null, "45 Civil Lines", null, "302001"),
        new PackageDto("Box", "Fabric samples", 2, 5m, 40m, 30m, 20m, 2500m, false, "Keep dry"),
        paymentMode, cod);

    public async ValueTask DisposeAsync()
    {
        if (factory is null) return;
        await using (var scope = factory.Services.CreateAsyncScope())
            await scope.ServiceProvider.GetRequiredService<AppDbContext>().Database.EnsureDeletedAsync();
        await factory.DisposeAsync();
        if (Directory.Exists(FileRoot)) Directory.Delete(FileRoot, recursive: true);
    }
}

/// <summary>Records delivery codes instead of sending SMS/email.</summary>
public sealed class CapturingOtpSender : IDeliveryOtpSender
{
    private readonly List<DeliveryOtpMessage> sent = [];
    public bool IsDevelopmentOnly => false;
    public Task SendAsync(DeliveryOtpMessage message, CancellationToken ct) { lock (sent) sent.Add(message); return Task.CompletedTask; }
    public string LastCodeFor(string trackingNumber) { lock (sent) return sent.Last(m => m.TrackingNumber == trackingNumber).Code; }
    public int CountFor(string trackingNumber) { lock (sent) return sent.Count(m => m.TrackingNumber == trackingNumber); }
}

/// <summary>Fixture variant with delivery codes required for cash-on-delivery shipments.</summary>
public sealed class OtpApiFixture : ApiFixture
{
    protected override string OtpMode => "CodOnly";
}

/// <summary>Fixture variant allowing three API sign-in requests per window, for the rate-limit test.</summary>
public sealed class TightAuthLimitApiFixture : ApiFixture
{
    protected override int AuthAttemptsPerWindow => 3;
}

/// <summary>Fixture variant with a tiny not-found allowance, for the anti-enumeration test.</summary>
public sealed class StrictThrottleApiFixture : ApiFixture
{
    protected override int MaxNotFoundPerWindow => 3;
}
