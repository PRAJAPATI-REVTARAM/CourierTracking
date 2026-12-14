using CourierTracking.Infrastructure.FileStorage;
using CourierTracking.Infrastructure.Identity;
using CourierTracking.Web.Services;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace CourierTracking.UnitTests.Security;

public sealed class ContentSecurityPolicyTests
{
    private static Dictionary<string, string> Directives(string policy) => policy
        .Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
        .Select(d => d.Split(' ', 2))
        .ToDictionary(p => p[0], p => p.Length > 1 ? p[1] : "");

    [Fact]
    public void Scripts_come_only_from_the_site_itself()
    {
        var csp = Directives(SecurityHeaders.DefaultPolicy);
        Assert.Equal("'self'", csp["script-src"]);
        Assert.DoesNotContain("unsafe-eval", SecurityHeaders.DefaultPolicy);
        Assert.DoesNotContain("'unsafe-inline'", csp["script-src"]);
    }

    [Fact]
    public void Framing_plugins_and_foreign_form_posts_are_blocked()
    {
        var csp = Directives(SecurityHeaders.DefaultPolicy);
        Assert.Equal("'none'", csp["frame-ancestors"]);
        Assert.Equal("'none'", csp["object-src"]);
        Assert.Equal("'self'", csp["form-action"]);
        Assert.Equal("'self'", csp["base-uri"]);
        Assert.Equal("'self'", csp["default-src"]);
    }

    [Fact]
    public void Only_the_camera_is_allowed_and_only_for_this_site()
    {
        Assert.Contains("camera=(self)", SecurityHeaders.PermissionsPolicy);
        Assert.Contains("geolocation=()", SecurityHeaders.PermissionsPolicy);
        Assert.Contains("microphone=()", SecurityHeaders.PermissionsPolicy);
    }
}

public sealed class MfaCodeFormatTests
{
    [Theory]
    [InlineData("123456", "123456")]
    [InlineData(" 123 456 ", "123456")]
    [InlineData("123-456", "123456")]
    [InlineData(null, "")]
    public void Authenticator_codes_are_reduced_to_digits(string? typed, string expected) =>
        Assert.Equal(expected, MfaService.Normalize(typed));

    [Theory]
    [InlineData("abcde-fghij", "ABCDE-FGHIJ")]
    [InlineData("ABCDEFGHIJ", "ABCDE-FGHIJ")]
    [InlineData("abcde fghij", "ABCDE-FGHIJ")]
    [InlineData("ABC", "ABC")] // wrong length is passed through so it fails the check rather than matching something else
    public void Recovery_codes_accept_case_spaces_and_a_missing_hyphen(string typed, string expected) =>
        Assert.Equal(expected, MfaService.NormalizeRecoveryCode(typed));
}

public sealed class AuditTextTests
{
    [Theory]
    [InlineData("Receiver.AddressLine1", "Receiver address line 1")]
    [InlineData("BranchId", "Branch")]
    [InlineData("LockoutEndUtc", "Lockout end")]
    [InlineData("Sender.Mobile", "Sender mobile")]
    [InlineData("Receiver.IdentityNumber", "Receiver identity number")]
    [InlineData("Id", "Id")]
    public void Property_names_read_as_words(string property, string expected) =>
        Assert.Equal(expected, PortalText.AuditProperty(property));
}

public sealed class FileStorageHealthCheckTests : IDisposable
{
    private readonly string root = Path.Combine(Path.GetTempPath(), "ct-health-" + Guid.NewGuid().ToString("N"));

    private sealed class Env(string contentRoot) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Test";
        public string ApplicationName { get; set; } = "Test";
        public string ContentRootPath { get; set; } = contentRoot;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }

    private async Task<HealthCheckResult> CheckAsync(LocalFileStorage storage)
    {
        var check = new FileStorageHealthCheck(storage);
        var context = new HealthCheckContext { Registration = new HealthCheckRegistration("file-storage", check, HealthStatus.Unhealthy, null) };
        return await check.CheckHealthAsync(context, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task Writable_folder_is_healthy_and_the_probe_file_is_removed()
    {
        var storage = new LocalFileStorage(Options.Create(new FileStorageOptions { RootPath = root }), new Env(Path.GetTempPath()));
        var result = await CheckAsync(storage);
        Assert.Equal(HealthStatus.Healthy, result.Status);
        Assert.Empty(Directory.GetFiles(root));
    }

    [Fact]
    public async Task Unusable_folder_is_unhealthy_without_revealing_the_path()
    {
        var storage = new LocalFileStorage(Options.Create(new FileStorageOptions { RootPath = root }), new Env(Path.GetTempPath()));
        // The volume disappears and something else takes its place.
        Directory.Delete(root);
        await File.WriteAllTextAsync(root, "not a folder", TestContext.Current.CancellationToken);

        var result = await CheckAsync(storage);
        Assert.Equal(HealthStatus.Unhealthy, result.Status);
        Assert.DoesNotContain(root, result.Description);
    }

    public void Dispose()
    {
        if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
        else if (File.Exists(root)) File.Delete(root);
    }
}

public sealed class TrendTimeZoneTests
{
    [Fact]
    public void Zone_without_daylight_saving_has_one_offset()
    {
        var ist = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var segments = CourierTracking.Infrastructure.Queries.TrendQueries.OffsetSegments(ist, new DateTime(2025, 12, 31, 18, 30, 0), new DateTime(2026, 12, 31, 18, 30, 0));
        var only = Assert.Single(segments);
        Assert.Equal(330, only.OffsetMinutes);
    }

    [Fact]
    public void Daylight_saving_changes_are_found_to_the_minute()
    {
        var london = TimeZoneInfo.FindSystemTimeZoneById("Europe/London");
        var segments = CourierTracking.Infrastructure.Queries.TrendQueries.OffsetSegments(london, new DateTime(2026, 1, 1), new DateTime(2027, 1, 1));
        Assert.Equal(3, segments.Count);
        Assert.Equal((new DateTime(2026, 1, 1), 0d), segments[0]);
        Assert.Equal((new DateTime(2026, 3, 29, 1, 0, 0), 60d), segments[1]);  // clocks go forward at 01:00 UTC
        Assert.Equal((new DateTime(2026, 10, 25, 1, 0, 0), 0d), segments[2]);  // and back at 01:00 UTC
    }

    [Fact]
    public void Code_like_search_terms_use_the_number_indexes_and_names_do_not()
    {
        Assert.Equal("CRX2026000123", CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("crx 2026-000123"));
        Assert.Equal("CRX1000", CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("CRX1000"));
        Assert.Equal("PO48213", CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("PO-48213"));
        Assert.Null(CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("kapoor"));
        Assert.Null(CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("9876543210")); // phone numbers keep the full search
        Assert.Null(CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("CRX12"));      // too short to narrow anything
        Assert.Null(CourierTracking.Infrastructure.Queries.ShipmentQueries.CodeLike("Sector 45"));
    }
}
