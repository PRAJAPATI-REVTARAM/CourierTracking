using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Identity;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 9: central audit log, security headers and per-account rate limit.</summary>
public sealed class AuditAndHeadersApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<List<AuditLogDto>> AuditAsync(string query)
    {
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var page = await admin.GetFromJsonAsync<PagedResult<AuditLogDto>>("/api/v1/audit-logs?pageSize=100&" + query, ct);
        return page!.Items;
    }

    [Fact]
    public async Task Bookings_edits_cancellations_and_configuration_changes_are_audited_with_the_actor()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");

        using (var created = await admin.PostAsJsonAsync("/api/v1/branches", new CreateBranchRequest("AUD-01", "Audit Test Branch", fixture.OriginCityId, "1 Audit Road"), ct))
            Assert.True(created.IsSuccessStatusCode, await created.Content.ReadAsStringAsync(ct));
        var branchEntry = Assert.Single(await AuditAsync("entityType=Branch&q=AUD-01"));
        Assert.Equal(AuditActions.Created, branchEntry.Action);
        Assert.Equal(AuditCategories.Data, branchEntry.Category);
        Assert.Equal(fixture.AdminId, branchEntry.UserId);
        Assert.Contains(branchEntry.Changes, c => c.Property == "Name" && c.New == "Audit Test Branch");
        Assert.NotNull(branchEntry.CorrelationId);

        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        var booked = await manager.PostAsJsonAsync("/api/v1/shipments", fixture.ShipmentForm(), ct);
        Assert.Equal(HttpStatusCode.Created, booked.StatusCode);
        var shipment = (await booked.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
        using (var cancel = await manager.PostAsJsonAsync($"/api/v1/shipments/{shipment.Id}/cancel", new CancelShipmentRequest("Customer changed their mind"), ct))
            Assert.True(cancel.IsSuccessStatusCode, await cancel.Content.ReadAsStringAsync(ct));

        var history = await AuditAsync($"entityType=Shipment&entityId={shipment.Id}");
        Assert.Equal(2, history.Count);
        Assert.All(history, e => Assert.Equal(shipment.TrackingNumber, e.EntityLabel));
        Assert.All(history, e => Assert.Equal(fixture.ManagerId, e.UserId));
        var booking = Assert.Single(history, e => e.Action == AuditActions.Created);
        Assert.Equal("Shipment booked", booking.Summary);
        Assert.Empty(booking.Changes); // personal details of a new booking are not copied into the log
        var cancellation = Assert.Single(history, e => e.Action == AuditActions.Updated);
        Assert.Equal("Cancelled: Customer changed their mind", cancellation.Summary);
        // Status progress lives in the tracking history, not here.
        Assert.DoesNotContain(cancellation.Changes, c => c.Property == "Status");
    }

    [Fact]
    public async Task Sign_in_outcomes_are_recorded_and_unchanged_account_saves_are_not()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();
        using (var wrong = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("agent.it@courier.test", "not-the-password"), ct))
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        using (var unknown = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("nobody@courier.test", "Secret-typed-here-1"), ct))
            Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        using (var ok = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("agent.it@courier.test", ApiFixture.Password), ct))
            Assert.Equal(HttpStatusCode.OK, ok.StatusCode);

        var agentEvents = await AuditAsync($"userId={fixture.DeliveryAgentId}&category=Security");
        Assert.Contains(agentEvents, e => e.Action == AuditActions.SignInFailed && e.Summary == "API sign-in: wrong password");
        Assert.Contains(agentEvents, e => e.Action == AuditActions.TokenIssued);
        Assert.All(agentEvents, e => Assert.Equal("agent.it@courier.test", e.UserName));
        // The attempted name for an unknown account is never stored (people type passwords into the email box).
        var unknownEntry = Assert.Single(await AuditAsync("action=SignInFailed&q=unknown account"));
        Assert.Null(unknownEntry.UserName);
        Assert.Empty(await AuditAsync("q=nobody@courier.test"));

        // A failed password only bumps the failure counter, which is not audited: Identity marks every column modified,
        // and the log must not report a password change or an unlock that never happened.
        var accountRows = await AuditAsync($"entityType=StaffAccount&action=Updated&entityId={fixture.DeliveryAgentId}");
        Assert.True(accountRows.Count == 0, JsonSerializer.Serialize(accountRows));
    }

    [Fact]
    public async Task Only_administrators_read_the_log_and_refusals_are_recorded()
    {
        fixture.SkipIfUnavailable();
        using var manager = fixture.CreateStaffClient(fixture.OtherManagerId, "BranchManager");
        using (var refused = await manager.GetAsync("/api/v1/audit-logs", ct))
            Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var denied = await AuditAsync($"action=AccessDenied&userId={fixture.OtherManagerId}");
        Assert.Contains(denied, e => e.Summary == "GET /api/v1/audit-logs");

        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var export = await admin.GetAsync("/api/v1/audit-logs/export?category=Security", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.StartsWith("text/csv", export.Content.Headers.ContentType?.ToString());
        var csv = await export.Content.ReadAsStringAsync(ct);
        Assert.Contains("Time (UTC),Category,Action", csv);
        Assert.Contains(await AuditAsync("action=Exported"), e => e.EntityType == "AuditLog" && e.UserId == fixture.AdminId);

        using var badDates = await admin.GetAsync("/api/v1/audit-logs?from=2026-12-10&to=2026-12-01", ct);
        Assert.Equal(HttpStatusCode.BadRequest, badDates.StatusCode);
    }

    [Fact]
    public async Task Api_responses_carry_security_headers_and_signed_in_data_is_not_cached()
    {
        fixture.SkipIfUnavailable();
        using var anonymous = fixture.CreatePublicClient();
        using var tracking = await anonymous.GetAsync("/api/v1/tracking/CRX2099999999", ct);
        Assert.Equal("nosniff", tracking.Headers.GetValues("X-Content-Type-Options").Single());
        Assert.Equal("DENY", tracking.Headers.GetValues("X-Frame-Options").Single());
        Assert.Contains("default-src 'none'", tracking.Headers.GetValues("Content-Security-Policy").Single());
        Assert.False(tracking.Headers.Contains("Server"));

        using var staff = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var branches = await staff.GetAsync("/api/v1/branches", ct);
        Assert.True(branches.Headers.CacheControl?.NoStore);
    }
}

/// <summary>Phase 9: two-step verification (authenticator app) for API sign-in, with recovery codes and administrator reset.</summary>
public sealed class MfaApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Setup_enable_sign_in_with_code_recovery_code_and_admin_reset()
    {
        fixture.SkipIfUnavailable();
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        Assert.False((await staff.GetFromJsonAsync<MfaStatusDto>("/api/v1/me/mfa", ct))!.Enabled);

        var setupResponse = await staff.PostAsync("/api/v1/me/mfa/setup", null, ct);
        Assert.True(setupResponse.IsSuccessStatusCode, await setupResponse.Content.ReadAsStringAsync(ct));
        var setup = (await setupResponse.Content.ReadFromJsonAsync<MfaSetupDto>(ct))!;
        Assert.True(setup.AuthenticatorUri.StartsWith("otpauth://totp/CourierTracking:staff.it%40courier.test?secret=", StringComparison.Ordinal), setup.AuthenticatorUri);
        var key = setup.SharedKey.Replace(" ", "").ToUpperInvariant();
        // Starting setup must not end the session it is done from.
        Assert.True((await staff.GetFromJsonAsync<MfaStatusDto>("/api/v1/me/mfa", ct))!.SetupPending);

        using (var wrong = await staff.PostAsJsonAsync("/api/v1/me/mfa/enable", new MfaCodeRequest("000000"), ct))
            Assert.Equal(HttpStatusCode.BadRequest, wrong.StatusCode);
        var enable = await staff.PostAsJsonAsync("/api/v1/me/mfa/enable", new MfaCodeRequest(Totp.Code(key)), ct);
        Assert.True(enable.IsSuccessStatusCode, await enable.Content.ReadAsStringAsync(ct));
        var codes = (await enable.Content.ReadFromJsonAsync<MfaRecoveryCodesDto>(ct))!.Codes;
        Assert.Equal(MfaService.RecoveryCodeCount, codes.Count);

        // Turning it on changed the security stamp: the token used so far stops working.
        using (var stale = await staff.GetAsync("/api/v1/me/mfa", ct))
            Assert.Equal(HttpStatusCode.Unauthorized, stale.StatusCode);

        using var client = fixture.CreatePublicClient();
        var noCode = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("staff.it@courier.test", ApiFixture.Password), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, noCode.StatusCode);
        using (var problem = JsonDocument.Parse(await noCode.Content.ReadAsStringAsync(ct)))
            Assert.True(problem.RootElement.GetProperty("mfaRequired").GetBoolean());

        using (var withCode = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("staff.it@courier.test", ApiFixture.Password, Totp.Code(key)), ct))
            Assert.Equal(HttpStatusCode.OK, withCode.StatusCode);

        // A recovery code works once, typed in lower case and without the hyphen.
        var typed = codes[0].Replace("-", "").ToLowerInvariant();
        using (var recovery = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("staff.it@courier.test", ApiFixture.Password, typed), ct))
            Assert.Equal(HttpStatusCode.OK, recovery.StatusCode);
        using (var reused = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("staff.it@courier.test", ApiFixture.Password, typed), ct))
            Assert.Equal(HttpStatusCode.Unauthorized, reused.StatusCode);

        // An administrator resets it (lost phone): password-only sign-in works again.
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using (var reset = await admin.PostAsync($"/api/v1/staff/{fixture.PickupStaffId}/mfa/reset", null, ct))
            Assert.Equal(HttpStatusCode.NoContent, reset.StatusCode);
        using (var plain = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("staff.it@courier.test", ApiFixture.Password), ct))
            Assert.Equal(HttpStatusCode.OK, plain.StatusCode);

        var events = (await admin.GetFromJsonAsync<PagedResult<AuditLogDto>>($"/api/v1/audit-logs?category=Security&pageSize=100&userId={fixture.PickupStaffId}", ct))!.Items;
        Assert.Contains(events, e => e.Action == AuditActions.MfaEnabled && e.UserId == fixture.PickupStaffId);
        Assert.Contains(events, e => e.Action == AuditActions.RecoveryCodeUsed);
        Assert.Contains(events, e => e.Action == AuditActions.MfaChallengeFailed);
        // The reset names the administrator as the actor and the staff account as the record.
        var reset2 = Assert.Single((await admin.GetFromJsonAsync<PagedResult<AuditLogDto>>("/api/v1/audit-logs?action=MfaReset", ct))!.Items);
        Assert.Equal(fixture.AdminId, reset2.UserId);
        Assert.Equal(fixture.PickupStaffId, reset2.EntityId);
    }

    [Fact]
    public async Task Wrong_codes_count_towards_lockout()
    {
        fixture.SkipIfUnavailable();
        var key = await EnableForAsync(fixture.OtherAgentId, "agent.jpr@courier.test");
        using var client = fixture.CreatePublicClient();
        for (var i = 0; i < 5; i++)
            using (var wrong = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("agent.jpr@courier.test", ApiFixture.Password, "111111"), ct))
                Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        // Locked: even the right code is refused now.
        using var right = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("agent.jpr@courier.test", ApiFixture.Password, Totp.Code(key)), ct);
        Assert.Equal(HttpStatusCode.Unauthorized, right.StatusCode);
    }

    /// <summary>Turns MFA on for an account directly and returns its authenticator key.</summary>
    private async Task<string> EnableForAsync(string userId, string email)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var mfa = scope.ServiceProvider.GetRequiredService<MfaService>();
        var user = (await users.FindByIdAsync(userId))!;
        var setup = (await mfa.BeginSetupAsync(user))!;
        var key = setup.SharedKey.Replace(" ", "").ToUpperInvariant();
        Assert.NotNull(await mfa.EnableAsync(user, Totp.Code(key)));
        return key;
    }
}

/// <summary>Security:RequireMfaForRoles: an account in a listed role cannot use the API until it has set up two-step verification.</summary>
public sealed class RequiredMfaApiFixture : ApiFixture
{
    protected override IReadOnlyDictionary<string, string> ExtraSettings => new Dictionary<string, string>
    {
        ["Security:RequireMfaForRoles:0"] = "DeliveryAgent",
        ["RateLimits:AuthenticatedRequestsPerMinute"] = "40",
    };
}

public sealed class RequiredMfaApiTests(RequiredMfaApiFixture fixture) : IClassFixture<RequiredMfaApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Accounts_in_a_required_role_must_set_up_two_step_verification_first()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();
        using (var login = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("agent.it@courier.test", ApiFixture.Password), ct))
            Assert.Equal(HttpStatusCode.Forbidden, login.StatusCode);
        // Other roles are unaffected.
        using (var manager = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("manager.it@courier.test", ApiFixture.Password), ct))
            Assert.Equal(HttpStatusCode.OK, manager.StatusCode);

        // A portal session marked "set up first" can reach only its own /me endpoints.
        using var gated = fixture.Factory.CreateClient();
        gated.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", WithSetupClaim(fixture.DeliveryAgentId));
        using (var work = await gated.GetAsync("/api/v1/shipments", ct)) Assert.Equal(HttpStatusCode.Forbidden, work.StatusCode);
        using (var me = await gated.GetAsync("/api/v1/me/mfa", ct))
        {
            Assert.Equal(HttpStatusCode.OK, me.StatusCode);
            Assert.True((await me.Content.ReadFromJsonAsync<MfaStatusDto>(ct))!.Required);
        }
        using (var disable = await gated.PostAsJsonAsync("/api/v1/me/mfa/disable", new MfaCodeRequest("123456"), ct))
            Assert.Equal(HttpStatusCode.BadRequest, disable.StatusCode); // cannot be turned off for a required role
    }

    [Fact]
    public async Task Each_account_has_its_own_request_budget()
    {
        fixture.SkipIfUnavailable();
        using var busy = fixture.CreateStaffClient(fixture.OtherBranchStaffId, "Staff");
        var statuses = new List<HttpStatusCode>();
        for (var i = 0; i < 45; i++)
            using (var r = await busy.GetAsync("/api/v1/me/preferences", ct)) statuses.Add(r.StatusCode);
        Assert.Contains(HttpStatusCode.TooManyRequests, statuses);
        Assert.Equal(40, statuses.Count(s => s == HttpStatusCode.OK));

        // Another account is not affected by the first one's burst.
        using var other = fixture.CreateStaffClient(fixture.OtherManagerId, "BranchManager");
        using var fine = await other.GetAsync("/api/v1/me/preferences", ct);
        Assert.Equal(HttpStatusCode.OK, fine.StatusCode);
    }

    private string WithSetupClaim(string userId)
    {
        var handler = new Microsoft.IdentityModel.JsonWebTokens.JsonWebTokenHandler();
        var claims = new List<System.Security.Claims.Claim>
        {
            new("sub", userId), new(System.Security.Claims.ClaimTypes.Name, userId),
            new("ct_sstamp", fixture.SecurityStamp(userId)), new(System.Security.Claims.ClaimTypes.Role, "DeliveryAgent"),
            new("ct_mfa_setup", "true"),
        };
        return handler.CreateToken(new Microsoft.IdentityModel.Tokens.SecurityTokenDescriptor
        {
            Issuer = "CourierTracking.Web", Audience = "CourierTracking.Api", Subject = new System.Security.Claims.ClaimsIdentity(claims),
            Expires = DateTime.UtcNow.AddMinutes(30),
            SigningCredentials = new Microsoft.IdentityModel.Tokens.SigningCredentials(
                new Microsoft.IdentityModel.Tokens.SymmetricSecurityKey(System.Text.Encoding.UTF8.GetBytes("CHANGE-THIS-DEV-ONLY-KEY-AT-LEAST-32-CHARS-2026")),
                Microsoft.IdentityModel.Tokens.SecurityAlgorithms.HmacSha256),
        });
    }
}

/// <summary>RFC 6238 TOTP (HMAC-SHA1, 30-second steps, 6 digits), as an authenticator app computes it.</summary>
internal static class Totp
{
    public static string Code(string base32Key)
    {
        var counter = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 30;
        var message = BitConverter.GetBytes(counter);
        if (BitConverter.IsLittleEndian) Array.Reverse(message);
        var hash = HMACSHA1.HashData(Base32(base32Key), message);
        var offset = hash[^1] & 0x0f;
        var binary = ((hash[offset] & 0x7f) << 24) | (hash[offset + 1] << 16) | (hash[offset + 2] << 8) | hash[offset + 3];
        return (binary % 1_000_000).ToString("D6");
    }

    private static byte[] Base32(string text)
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZ234567";
        var bytes = new List<byte>();
        int buffer = 0, bits = 0;
        foreach (var c in text.TrimEnd('='))
        {
            buffer = (buffer << 5) | alphabet.IndexOf(c);
            bits += 5;
            if (bits >= 8) { bytes.Add((byte)(buffer >> (bits - 8))); bits -= 8; }
        }
        return [.. bytes];
    }
}
