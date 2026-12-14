using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using Microsoft.AspNetCore.Identity;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 2 re-verification: API token sign-in (login, refresh rotation, logout), role authorization and health checks.</summary>
public sealed class AuthAndAuthorizationApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<HttpResponseMessage> LoginAsync(HttpClient client, string email, string password) =>
        await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest(email, password), ct);

    private async Task<ApiTokenResponse> LoginOkAsync(HttpClient client, string email)
    {
        var response = await LoginAsync(client, email, ApiFixture.Password);
        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<ApiTokenResponse>(ct))!;
    }

    private Task<HttpResponseMessage> RefreshAsync(HttpClient client, string token) =>
        client.PostAsJsonAsync("/api/v1/auth/refresh", new ApiRefreshRequest(token), ct);

    private async Task<HttpStatusCode> GetWithTokenAsync(string path, string accessToken)
    {
        using var client = fixture.CreatePublicClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", accessToken);
        return (await client.GetAsync(path, ct)).StatusCode;
    }

    private async Task<string> CreateUserAsync(string role)
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var users = scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>();
        var email = $"auth.{Guid.NewGuid():N}@courier.test";
        var user = new AppUser { UserName = email, Email = email, EmailConfirmed = true, DisplayName = "Auth test", BranchId = fixture.BranchId };
        Assert.True((await users.CreateAsync(user, ApiFixture.Password)).Succeeded);
        await users.AddToRoleAsync(user, role);
        return email;
    }

    [Fact]
    public async Task Login_returns_tokens_that_authorize_api_calls_with_the_users_roles()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();

        var tokens = await LoginOkAsync(client, "staff.it@courier.test");

        Assert.Equal("Bearer", tokens.TokenType);
        Assert.InRange(tokens.AccessTokenExpiresUtc, DateTime.UtcNow.AddMinutes(10), DateTime.UtcNow.AddMinutes(16));
        Assert.True(tokens.RefreshTokenExpiresUtc > DateTime.UtcNow.AddDays(13));
        Assert.Equal(HttpStatusCode.OK, await GetWithTokenAsync("/api/v1/shipments", tokens.AccessToken));
        // Staff may not open the dashboard: the token carries the Staff role only.
        Assert.Equal(HttpStatusCode.Forbidden, await GetWithTokenAsync("/api/v1/dashboard", tokens.AccessToken));
    }

    [Fact]
    public async Task Wrong_password_and_unknown_account_get_the_same_generic_401()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();

        var wrong = await LoginAsync(client, "manager.it@courier.test", "Not-The-Password-123");
        var unknown = await LoginAsync(client, "nobody@courier.test", "Not-The-Password-123");
        var empty = await LoginAsync(client, "", "");

        Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, unknown.StatusCode);
        var (wrongBody, unknownBody) = (await ProblemTextAsync(wrong), await ProblemTextAsync(unknown));
        Assert.Equal(wrongBody, unknownBody);
        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
    }

    private async Task<string> ProblemTextAsync(HttpResponseMessage response)
    {
        var problem = System.Text.Json.JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;
        return problem.GetProperty("title").GetString() + "|" + problem.GetProperty("detail").GetString();
    }

    [Fact]
    public async Task Five_wrong_passwords_lock_the_account_even_for_the_right_password()
    {
        fixture.SkipIfUnavailable();
        var email = await CreateUserAsync("Staff");
        using var client = fixture.CreatePublicClient();

        for (var i = 0; i < 5; i++) Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, email, "Wrong-Password-000")).StatusCode);

        Assert.Equal(HttpStatusCode.Unauthorized, (await LoginAsync(client, email, ApiFixture.Password)).StatusCode);
    }

    [Fact]
    public async Task Refresh_rotates_the_token_and_reusing_an_old_one_revokes_the_whole_family()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();
        var first = await LoginOkAsync(client, "agent.it@courier.test");

        var rotated = await RefreshAsync(client, first.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, rotated.StatusCode);
        var second = (await rotated.Content.ReadFromJsonAsync<ApiTokenResponse>(ct))!;
        Assert.NotEqual(first.RefreshToken, second.RefreshToken);
        Assert.Equal(HttpStatusCode.OK, await GetWithTokenAsync("/api/v1/shipments", second.AccessToken));

        // The first token was already exchanged: presenting it again looks like theft, so the newer token dies too.
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, first.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, second.RefreshToken)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, "not-a-real-token")).StatusCode);
    }

    [Fact]
    public async Task Logout_revokes_the_refresh_token()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();
        var tokens = await LoginOkAsync(client, "manager.it@courier.test");

        var logout = await client.PostAsJsonAsync("/api/v1/auth/logout", new ApiRefreshRequest(tokens.RefreshToken), ct);

        Assert.Equal(HttpStatusCode.NoContent, logout.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, tokens.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Locking_an_account_stops_both_its_access_token_and_its_refresh_token()
    {
        fixture.SkipIfUnavailable();
        var email = await CreateUserAsync("Staff");
        using var client = fixture.CreatePublicClient();
        var tokens = await LoginOkAsync(client, email);
        Assert.Equal(HttpStatusCode.OK, await GetWithTokenAsync("/api/v1/shipments", tokens.AccessToken));

        string userId;
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
            userId = (await scope.ServiceProvider.GetRequiredService<UserManager<AppUser>>().FindByEmailAsync(email))!.Id;
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var locked = await admin.PostAsJsonAsync($"/api/v1/staff/{userId}/lock", new SetStaffLockRequest(true), ct);
        Assert.True(locked.IsSuccessStatusCode, await locked.Content.ReadAsStringAsync(ct));

        Assert.Equal(HttpStatusCode.Unauthorized, await GetWithTokenAsync("/api/v1/shipments", tokens.AccessToken));
        Assert.Equal(HttpStatusCode.Unauthorized, (await RefreshAsync(client, tokens.RefreshToken)).StatusCode);
    }

    [Fact]
    public async Task Health_endpoints_report_liveness_and_database_readiness()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.CreatePublicClient();

        foreach (var path in new[] { "/health", "/health/live", "/health/ready" })
        {
            var response = await client.GetAsync(path, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
            Assert.Equal("Healthy", await response.Content.ReadAsStringAsync(ct));
        }
    }

    [Fact]
    public async Task A_missing_required_query_value_is_a_400_not_a_server_error()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");

        var response = await admin.GetAsync("/api/v1/operations/run-sheet", ct); // agentId omitted

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
    }

    public static TheoryData<string, string, string> RoleMatrix()
    {
        // method, path, roles allowed past the role policy (others must get 403). {id} is a random id: an allowed
        // role then gets 404 or 400, which is fine; the point is the role check, which runs first.
        var data = new TheoryData<string, string, string>
        {
            { "GET", "/api/v1/dashboard", "Admin,BranchManager" },
            { "GET", "/api/v1/staff", "Admin,BranchManager" },
            { "POST", "/api/v1/staff", "Admin" },
            { "POST", "/api/v1/staff/{id}/lock", "Admin" },
            { "GET", "/api/v1/branches", "Admin,BranchManager" },
            { "POST", "/api/v1/branches", "Admin" },
            { "POST", "/api/v1/shipments", "Admin,BranchManager,Staff" },
            { "POST", "/api/v1/shipments/{id}/cancel", "Admin,BranchManager" },
            { "PUT", "/api/v1/shipments/{id}/assignment", "Admin,BranchManager" },
            { "POST", "/api/v1/shipments/{id}/pod-files", "Admin,BranchManager,DeliveryAgent" },
            { "GET", "/api/v1/manifests/{id}", "Admin,BranchManager" },
            { "GET", "/api/v1/invoices", "Admin,BranchManager,Staff" },
            { "GET", "/api/v1/cod", "Admin,BranchManager" },
            { "GET", "/api/v1/billing/rate-cards", "Admin,BranchManager" },
            { "GET", "/api/v1/billing/settings", "Admin" },
            { "GET", "/api/v1/notifications/templates", "Admin" },
            { "POST", "/api/v1/locations/cities", "Admin" },
        };
        return data;
    }

    [Theory]
    [MemberData(nameof(RoleMatrix))]
    public async Task Each_role_is_allowed_or_refused_by_the_endpoint_policy(string method, string path, string allowedRoles)
    {
        fixture.SkipIfUnavailable();
        var url = path.Replace("{id}", Guid.NewGuid().ToString());
        var users = new Dictionary<string, string>
        {
            ["Admin"] = fixture.AdminId, ["BranchManager"] = fixture.ManagerId,
            ["Staff"] = fixture.PickupStaffId, ["DeliveryAgent"] = fixture.DeliveryAgentId,
        };
        var allowed = allowedRoles.Split(',');

        using (var anonymous = fixture.CreatePublicClient())
            Assert.Equal(HttpStatusCode.Unauthorized, (await SendAsync(anonymous, method, url)).StatusCode);

        foreach (var (role, userId) in users)
        {
            using var client = fixture.CreateStaffClient(userId, role);
            var status = (await SendAsync(client, method, url)).StatusCode;
            if (allowed.Contains(role)) Assert.True(status is not (HttpStatusCode.Forbidden or HttpStatusCode.Unauthorized), $"{role} {method} {path}: {status}");
            else Assert.True(status == HttpStatusCode.Forbidden, $"{role} {method} {path}: expected 403, got {status}");
        }
    }

    private Task<HttpResponseMessage> SendAsync(HttpClient client, string method, string url)
    {
        var request = new HttpRequestMessage(new HttpMethod(method), url);
        // Upload endpoints only match multipart requests; everything else takes JSON.
        if (url.EndsWith("/pod-files", StringComparison.Ordinal)) request.Content = new MultipartFormDataContent { { new StringContent("x"), "kind" } };
        else if (method != "GET") request.Content = JsonContent.Create(new { });
        return client.SendAsync(request, ct);
    }
}

/// <summary>The sign-in endpoints are rate-limited per client.</summary>
public sealed class AuthRateLimitApiTests(TightAuthLimitApiFixture fixture) : IClassFixture<TightAuthLimitApiFixture>
{
    [Fact]
    public async Task Sign_in_requests_beyond_the_limit_get_429()
    {
        fixture.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var client = fixture.CreatePublicClient();

        for (var i = 0; i < 3; i++)
            Assert.Equal(HttpStatusCode.Unauthorized, (await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("nobody@courier.test", "Wrong-Password-000"), ct)).StatusCode);

        var limited = await client.PostAsJsonAsync("/api/v1/auth/login", new ApiLoginRequest("nobody@courier.test", "Wrong-Password-000"), ct);
        Assert.Equal(HttpStatusCode.TooManyRequests, limited.StatusCode);
    }
}
