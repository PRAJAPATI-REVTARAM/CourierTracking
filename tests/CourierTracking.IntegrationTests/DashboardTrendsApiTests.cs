using System.Net;
using System.Net.Http.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 8: month-by-month dashboard trends (bookings, deliveries, SLA) and their branch scoping.</summary>
public sealed class DashboardTrendsApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<Guid> BookAsync(HttpClient client, Guid branchId)
    {
        var response = await client.PostAsJsonAsync("/api/v1/shipments", fixture.ShipmentForm(branchId: branchId), ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id;
    }

    [Fact]
    public async Task Trends_count_this_months_bookings_deliveries_and_sla_per_branch_scope()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var own = new[] { await BookAsync(admin, fixture.BranchId), await BookAsync(admin, fixture.BranchId), await BookAsync(admin, fixture.BranchId) };
        await BookAsync(admin, fixture.OtherBranchId);

        // Two of the branch's shipments delivered now: one on time, one a day late.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var now = DateTime.UtcNow;
            var today = DateOnly.FromDateTime(now);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET DeliveredUtc = {now}, ExpectedDeliveryDate = {today.AddDays(5)} WHERE Id = {own[0]}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET DeliveredUtc = {now}, ExpectedDeliveryDate = {today.AddDays(-2)} WHERE Id = {own[1]}", ct);
        }

        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        var trends = (await manager.GetFromJsonAsync<MonthlyTrendsDto>("/api/v1/dashboard/trends?months=6", ct))!;

        Assert.Equal("Gurugram Test Hub", trends.BranchName); // managers always see their own branch
        Assert.Equal(6, trends.Months.Count);
        var current = trends.Months[^1];
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"));
        Assert.Equal((local.Year, local.Month), (current.Year, current.Month));
        Assert.True(trends.Months.Zip(trends.Months.Skip(1)).All(p => new DateOnly(p.First.Year, p.First.Month, 1).AddMonths(1) == new DateOnly(p.Second.Year, p.Second.Month, 1)));
        Assert.Equal(3, current.Booked);
        Assert.Equal(2, current.Delivered);
        Assert.Equal(2, current.SlaMeasured);
        Assert.Equal(50d, current.SlaCompliance);
        Assert.All(trends.Months.SkipLast(1), m => Assert.Equal(0, m.Booked));

        var all = (await admin.GetFromJsonAsync<MonthlyTrendsDto>("/api/v1/dashboard/trends", ct))!;
        Assert.Null(all.BranchName);
        Assert.Equal(12, all.Months.Count);
        Assert.Equal(4, all.Months[^1].Booked);
    }

    [Fact]
    public async Task Sla_uses_the_business_local_delivery_date_around_midnight()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var ids = new[] { await BookAsync(admin, fixture.OtherBranchId), await BookAsync(admin, fixture.OtherBranchId), await BookAsync(admin, fixture.OtherBranchId) };

        // The 15th of last month (IST, UTC+5:30). 18:00 UTC is 23:30 that evening; 19:00 UTC is 00:30 the next day.
        var ist = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var local = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, ist);
        var day = new DateOnly(local.Year, local.Month, 15).AddMonths(-1);
        var at = day.ToDateTime(TimeOnly.MinValue);
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            // Booked last month too, so this month's booking counts in the other test are not affected.
            foreach (var id in ids) await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET BookedUtc = {at.AddDays(-3)} WHERE Id = {id}", ct);
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET DeliveredUtc = {at.AddHours(18)}, ExpectedDeliveryDate = {day} WHERE Id = {ids[0]}", ct);            // on time
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET DeliveredUtc = {at.AddHours(19)}, ExpectedDeliveryDate = {day} WHERE Id = {ids[1]}", ct);            // late: next local day
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET DeliveredUtc = {at.AddHours(19)}, ExpectedDeliveryDate = {day.AddDays(1)} WHERE Id = {ids[2]}", ct); // on time
        }

        var trends = (await admin.GetFromJsonAsync<MonthlyTrendsDto>($"/api/v1/dashboard/trends?months=3&branchId={fixture.OtherBranchId}", ct))!;
        var month = trends.Months.Single(m => m.Year == day.Year && m.Month == day.Month);
        Assert.Equal(3, month.Delivered);
        Assert.Equal(3, month.SlaMeasured);
        Assert.Equal(66.7, month.SlaCompliance); // comparing UTC dates would have said 100
    }

    [Fact]
    public async Task Trends_validate_the_month_count_and_refuse_staff()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/dashboard/trends?months=0", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/dashboard/trends?months=25", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await admin.GetAsync($"/api/v1/dashboard/trends?branchId={Guid.NewGuid()}", ct)).StatusCode);
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        Assert.Equal(HttpStatusCode.Forbidden, (await staff.GetAsync("/api/v1/dashboard/trends", ct)).StatusCode);
    }
}
