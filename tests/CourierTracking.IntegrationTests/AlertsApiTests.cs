using System.Net;
using System.Net.Http.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 8: the notification bell's alerts follow each user's role, branch and assignments; display preferences are per user.</summary>
public sealed class AlertsApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<Guid> BookAsync(HttpClient client, Guid branchId)
    {
        var response = await client.PostAsJsonAsync("/api/v1/shipments", fixture.ShipmentForm(branchId: branchId), ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id;
    }

    private async Task<Dictionary<string, AlertDto>> AlertsAsync(string userId, string role)
    {
        using var client = fixture.CreateStaffClient(userId, role);
        var result = (await client.GetFromJsonAsync<AlertsDto>("/api/v1/me/alerts", ct))!;
        Assert.All(result.Items, a => Assert.True(a.Count > 0)); // only alerts with something to do
        return result.Items.ToDictionary(a => a.Key);
    }

    [Fact]
    public async Task Alerts_are_counted_within_each_users_scope()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var scheduled = await BookAsync(admin, fixture.BranchId);
        var waiting = await BookAsync(admin, fixture.BranchId);
        await BookAsync(admin, fixture.OtherBranchId);

        using (var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager"))
        using (var r = await manager.PostAsJsonAsync("/api/v1/operations/pickups/schedule", new SchedulePickupsRequest(fixture.PickupStaffId, DateTime.UtcNow.AddHours(2), [scheduled]), ct))
            Assert.True(r.IsSuccessStatusCode, await r.Content.ReadAsStringAsync(ct));

        // One shipment past its promised date, and cash collected two days ago that has not been handed in.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var yesterday = DateOnly.FromDateTime(DateTime.UtcNow).AddDays(-2);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET ExpectedDeliveryDate = {yesterday} WHERE Id = {waiting}", ct);
            db.CodCollections.Add(CodCollection.Collect(waiting, 750m, DateTime.UtcNow.AddDays(-2), fixture.DeliveryAgentId, fixture.BranchId));
            await db.SaveChangesAsync(ct);
        }

        var managerAlerts = await AlertsAsync(fixture.ManagerId, "BranchManager");
        Assert.Equal(1, managerAlerts[AlertKeys.UnscheduledPickups].Count);
        Assert.Equal("info", managerAlerts[AlertKeys.UnscheduledPickups].Severity);
        Assert.NotNull(managerAlerts[AlertKeys.UnscheduledPickups].OldestUtc);
        Assert.Equal(1, managerAlerts[AlertKeys.Delayed].Count);
        Assert.Equal(1, managerAlerts[AlertKeys.CodNotDeposited].Count);
        Assert.Equal("warning", managerAlerts[AlertKeys.CodNotDeposited].Severity);
        Assert.False(managerAlerts.ContainsKey(AlertKeys.FailedNotifications)); // administrators only

        // The other branch sees only its own booking.
        var otherAlerts = await AlertsAsync(fixture.OtherManagerId, "BranchManager");
        Assert.Equal(1, otherAlerts[AlertKeys.UnscheduledPickups].Count);
        Assert.False(otherAlerts.ContainsKey(AlertKeys.Delayed));
        Assert.False(otherAlerts.ContainsKey(AlertKeys.CodNotDeposited));

        // Staff see the pickup assigned to them, not the branch's desk counts.
        var staffAlerts = await AlertsAsync(fixture.PickupStaffId, "Staff");
        Assert.Equal(1, staffAlerts[AlertKeys.MyPickups].Count);
        Assert.False(staffAlerts.ContainsKey(AlertKeys.UnscheduledPickups));
        Assert.False(staffAlerts.ContainsKey(AlertKeys.CodNotDeposited));
        Assert.False(staffAlerts.ContainsKey(AlertKeys.Delayed)); // the late shipment is not theirs

        // An agent with nothing assigned has nothing to do.
        Assert.Empty(await AlertsAsync(fixture.DeliveryAgentId, "DeliveryAgent"));

        var adminAlerts = await AlertsAsync(fixture.AdminId, "Admin");
        Assert.Equal(2, adminAlerts[AlertKeys.UnscheduledPickups].Count);
        Assert.Equal(1, adminAlerts[AlertKeys.Delayed].Count);
    }

    [Fact]
    public async Task Alerts_require_sign_in()
    {
        fixture.SkipIfUnavailable();
        using var anonymous = fixture.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync("/api/v1/me/alerts", ct)).StatusCode);
    }

    [Fact]
    public async Task Theme_preference_is_saved_per_user_and_validated()
    {
        fixture.SkipIfUnavailable();
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var agent = fixture.CreateStaffClient(fixture.DeliveryAgentId, "DeliveryAgent");
        Assert.Equal("system", (await manager.GetFromJsonAsync<UserPreferencesDto>("/api/v1/me/preferences", ct))!.Theme); // nothing chosen yet

        using (var saved = await manager.PutAsJsonAsync("/api/v1/me/preferences", new UpdatePreferencesRequest("dark"), ct))
            Assert.Equal(HttpStatusCode.NoContent, saved.StatusCode);
        Assert.Equal("dark", (await manager.GetFromJsonAsync<UserPreferencesDto>("/api/v1/me/preferences", ct))!.Theme);
        Assert.Equal("system", (await agent.GetFromJsonAsync<UserPreferencesDto>("/api/v1/me/preferences", ct))!.Theme); // another user is unaffected

        using (var invalid = await manager.PutAsJsonAsync("/api/v1/me/preferences", new UpdatePreferencesRequest("blue"), ct))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        Assert.Equal("dark", (await manager.GetFromJsonAsync<UserPreferencesDto>("/api/v1/me/preferences", ct))!.Theme);

        using var anonymous = fixture.Factory.CreateClient();
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PutAsJsonAsync("/api/v1/me/preferences", new UpdatePreferencesRequest("light"), ct)).StatusCode);
    }
}
