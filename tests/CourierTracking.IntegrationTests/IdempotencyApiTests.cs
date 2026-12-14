using System.Net;
using System.Net.Http.Json;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Idempotency-Key on create endpoints: retries return the first result, nothing is created twice.</summary>
public sealed class IdempotencyApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private static HttpRequestMessage Post(string url, object body, string key)
    {
        var request = new HttpRequestMessage(HttpMethod.Post, url) { Content = JsonContent.Create(body) };
        request.Headers.Add("Idempotency-Key", key);
        return request;
    }

    private async Task<int> ShipmentCountAsync()
    {
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().Shipments.CountAsync(ct);
    }

    [Fact]
    public async Task Retried_booking_returns_the_first_shipment_and_books_once()
    {
        fixture.SkipIfUnavailable();
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        var form = fixture.ShipmentForm(sender: "Idempotent Sender");
        var key = Guid.NewGuid().ToString("N");
        var before = await ShipmentCountAsync();

        using var first = await staff.SendAsync(Post("/api/v1/shipments", form, key), ct);
        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        var created = (await first.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
        Assert.False(first.Headers.Contains("Idempotency-Replayed"));

        using var retry = await staff.SendAsync(Post("/api/v1/shipments", form, key), ct);
        Assert.Equal(HttpStatusCode.Created, retry.StatusCode);
        Assert.Equal("true", retry.Headers.GetValues("Idempotency-Replayed").Single());
        Assert.Equal(first.Headers.Location, retry.Headers.Location);
        var replayed = (await retry.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
        Assert.Equal(created.Id, replayed.Id);
        Assert.Equal(created.TrackingNumber, replayed.TrackingNumber);
        Assert.Equal(before + 1, await ShipmentCountAsync());

        // The same key with a different booking is refused rather than silently answered with the old shipment.
        using var changed = await staff.SendAsync(Post("/api/v1/shipments", fixture.ShipmentForm(sender: "Someone Else"), key), ct);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, changed.StatusCode);

        // Keys belong to one account: another user's identical key books normally.
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var other = await manager.SendAsync(Post("/api/v1/shipments", form, key), ct);
        Assert.Equal(HttpStatusCode.Created, other.StatusCode);
        Assert.NotEqual(created.Id, (await other.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id);
        Assert.Equal(before + 2, await ShipmentCountAsync());
    }

    [Fact]
    public async Task Simultaneous_duplicates_create_one_shipment()
    {
        fixture.SkipIfUnavailable();
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        var form = fixture.ShipmentForm(sender: "Double Click");
        var key = Guid.NewGuid().ToString("N");
        var before = await ShipmentCountAsync();

        var responses = await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => staff.SendAsync(Post("/api/v1/shipments", form, key), ct)));
        try
        {
            // Each one either created the shipment, replayed it, or was told the first is still running (409).
            Assert.All(responses, r => Assert.Contains(r.StatusCode, new[] { HttpStatusCode.Created, HttpStatusCode.Conflict }));
            Assert.Contains(responses, r => r.StatusCode == HttpStatusCode.Created);
            Assert.Equal(before + 1, await ShipmentCountAsync());
        }
        finally { foreach (var r in responses) r.Dispose(); }
    }

    [Fact]
    public async Task Failed_request_releases_the_key_and_requests_without_a_key_are_unchanged()
    {
        fixture.SkipIfUnavailable();
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        var key = Guid.NewGuid().ToString("N");

        // A validation failure is not remembered: the corrected form can be sent with the same key.
        using (var invalid = await staff.SendAsync(Post("/api/v1/shipments", fixture.ShipmentForm(sender: ""), key), ct))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        using (var fixedUp = await staff.SendAsync(Post("/api/v1/shipments", fixture.ShipmentForm(sender: "Corrected Sender"), key), ct))
            Assert.Equal(HttpStatusCode.Created, fixedUp.StatusCode);

        using (var tooLong = await staff.SendAsync(Post("/api/v1/shipments", fixture.ShipmentForm(), new string('k', 101)), ct))
            Assert.Equal(HttpStatusCode.BadRequest, tooLong.StatusCode);

        var form = fixture.ShipmentForm(sender: "No Key");
        using var a = await staff.PostAsJsonAsync("/api/v1/shipments", form, ct);
        using var b = await staff.PostAsJsonAsync("/api/v1/shipments", form, ct);
        Assert.Equal(HttpStatusCode.Created, a.StatusCode);
        Assert.Equal(HttpStatusCode.Created, b.StatusCode);
        Assert.NotEqual((await a.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id, (await b.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id);
    }

    [Fact]
    public async Task Expired_records_are_removed_by_the_cleanup_job()
    {
        fixture.SkipIfUnavailable();
        await using var scope = fixture.Factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.IdempotencyRecords.Add(new IdempotencyRecord
        {
            UserId = fixture.PickupStaffId, Key = "expired-" + Guid.NewGuid().ToString("N"), Endpoint = "POST /api/v1/shipments",
            RequestHash = new byte[32], StatusCode = 201, CreatedUtc = DateTime.UtcNow.AddDays(-2), ExpiresUtc = DateTime.UtcNow.AddDays(-1),
        });
        await db.SaveChangesAsync(ct);

        var (keys, _) = await fixture.Factory.Services.GetRequiredService<ExpiredRecordCleanup>().RunOnceAsync(ct);
        Assert.True(keys >= 1);
        Assert.False(await db.IdempotencyRecords.AnyAsync(r => r.ExpiresUtc < DateTime.UtcNow, ct));
    }
}
