using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.SignalR;
using Microsoft.AspNetCore.SignalR.Client;

namespace CourierTracking.IntegrationTests;

public sealed class PublicTrackingApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<ShipmentListItemDto> CreateShipmentAsync(HttpClient admin, string sender = "Asha Kapoor", string receiver = "Vikram Rao")
    {
        var response = await admin.PostAsJsonAsync("/api/v1/shipments",
            fixture.ShipmentForm(sender, receiver), ct);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
    }

    private async Task AssignAsync(HttpClient admin, Guid id)
    {
        var response = await admin.PutAsJsonAsync($"/api/v1/shipments/{id}/assignment",
            new AssignShipmentRequest(fixture.PickupStaffId, fixture.DeliveryAgentId, null), ct);
        Assert.Equal(HttpStatusCode.NoContent, response.StatusCode);
    }

    private async Task PostTransitionAsync(HttpClient client, Guid id, string action, string location, string note)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/shipments/{id}/{action}", new ShipmentTransitionRequest(location, note), ct);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{action}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(ct)}");
    }

    [Fact]
    public async Task Booked_shipment_can_be_operated_to_delivery_and_tracked_publicly_without_personal_data()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var agent = fixture.CreateStaffClient(fixture.DeliveryAgentId, "DeliveryAgent");

        // Regression: on an empty database this inserts the year's first TrackingSequences row
        // (previously failed with SQL error 544 because Year was an IDENTITY column).
        var shipment = await CreateShipmentAsync(admin);
        Assert.Matches(@"^CRX\d{4}\d{6}$", shipment.TrackingNumber);

        await AssignAsync(admin, shipment.Id);
        // Regression: each of these adds a TrackingEvent via the Shipment.Events navigation; previously EF issued
        // an UPDATE for the new event and failed with DbUpdateConcurrencyException (HTTP 409/500).
        await PostTransitionAsync(admin, shipment.Id, "pickup", "Gurugram", "Collected from 4th floor, call 98100XXXXX");
        await PostTransitionAsync(admin, shipment.Id, "dispatch", "Gurugram Hub", "Bag 7, internal seal 55-A");
        await PostTransitionAsync(agent, shipment.Id, "out-for-delivery", "Jaipur", "Agent route 3");
        var pod = await agent.PostAsJsonAsync($"/api/v1/shipments/{shipment.Id}/pod",
            new PodRequest("Vikram Rao", "Left with security guard Ramesh", "pod/2026/sig-001.png"), ct);
        Assert.Equal(HttpStatusCode.NoContent, pod.StatusCode);

        using var anonymous = fixture.CreatePublicClient();
        var response = await anonymous.GetAsync($"/api/v1/tracking/{shipment.TrackingNumber}", ct);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal("no-store", response.Headers.CacheControl?.ToString());

        var json = await response.Content.ReadAsStringAsync(ct);
        var dto = JsonSerializer.Deserialize<PublicTrackingDto>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("Delivered", dto.Status);
        Assert.True(dto.IsTerminal);
        Assert.NotNull(dto.DeliveredUtc);
        Assert.Equal(["Booked", "PickedUp", "InTransit", "OutForDelivery", "Delivered"], dto.Events.Select(e => e.Status));
        Assert.All(dto.Stages, s => Assert.Equal(TrackingStageStates.Completed, s.State));
        Assert.Equal("Gurugram Hub", dto.Events[2].Location);

        Assert.Equal("Express", dto.ServiceType);
        Assert.Equal(2, dto.PackageCount);

        foreach (var secret in new[] { "Asha", "Kapoor", "Vikram", "Rao", "98100", "98290", "MG Road", "Civil Lines", "122001", "302001", "example.com",
                                       "PO-7781", "Fabric", "Keep dry", "seal", "Ramesh", "security guard", "sig-001", "route 3" })
            Assert.DoesNotContain(secret, json, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task Pasted_tracking_numbers_are_normalised()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var shipment = await CreateShipmentAsync(admin);
        var pasted = string.Join("-", shipment.TrackingNumber.ToLowerInvariant().Chunk(5).Select(c => new string(c)));

        using var anonymous = fixture.CreatePublicClient();
        var dto = await anonymous.GetFromJsonAsync<PublicTrackingDto>($"/api/v1/tracking/{pasted}", ct);

        Assert.Equal(shipment.TrackingNumber, dto!.TrackingNumber);
        Assert.Equal("Booked", dto.Status);
    }

    [Theory]
    [InlineData("CRX1999000001", HttpStatusCode.NotFound, TrackingProblemCodes.NotFound)]
    [InlineData("abc", HttpStatusCode.BadRequest, TrackingProblemCodes.InvalidTrackingNumber)]
    [InlineData("CRX2026%27%3B--", HttpStatusCode.BadRequest, TrackingProblemCodes.InvalidTrackingNumber)]
    public async Task Failures_return_problem_details_with_a_stable_code(string number, HttpStatusCode status, string code)
    {
        fixture.SkipIfUnavailable();
        using var anonymous = fixture.CreatePublicClient();

        var response = await anonymous.GetAsync($"/api/v1/tracking/{number}", ct);

        Assert.Equal(status, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        using var problem = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct));
        Assert.Equal(code, problem.RootElement.GetProperty("code").GetString());
        Assert.False(problem.RootElement.TryGetProperty("exception", out _));
    }

    [Fact]
    public async Task Concurrent_bookings_receive_unique_sequential_tracking_numbers()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");

        var created = await Task.WhenAll(Enumerable.Range(0, 8).Select(i => CreateShipmentAsync(admin, $"Sender {i}", $"Receiver {i}")));
        var numbers = created.Select(s => s.TrackingNumber).ToList();

        Assert.Equal(numbers.Count, numbers.Distinct().Count());
        var sequence = numbers.Select(n => long.Parse(n[^6..])).Order().ToList();
        Assert.Equal(Enumerable.Range((int)sequence[0], sequence.Count).Select(x => (long)x), sequence);
    }

    [Fact]
    public async Task Hub_pushes_public_safe_updates_to_subscribers()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var shipment = await CreateShipmentAsync(admin, "Hidden Sender", "Hidden Receiver");
        await AssignAsync(admin, shipment.Id);

        var server = fixture.Factory.Server;
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, TrackingHubContract.Path), o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();

        var received = new TaskCompletionSource<PublicTrackingDto>(TaskCreationOptions.RunContinuationsAsynchronously);
        hub.On<PublicTrackingDto>(TrackingHubContract.TrackingUpdated, update => received.TrySetResult(update));
        await hub.StartAsync(ct);
        await hub.InvokeAsync(TrackingHubContract.Subscribe, shipment.TrackingNumber.ToLowerInvariant(), ct);

        await PostTransitionAsync(admin, shipment.Id, "pickup", "Gurugram", "Do not show this note");

        var update = await received.Task.WaitAsync(TimeSpan.FromSeconds(15), ct);
        Assert.Equal(shipment.TrackingNumber, update.TrackingNumber);
        Assert.Equal("PickedUp", update.Status);
        Assert.Equal(2, update.Events.Count);
        Assert.DoesNotContain("Do not show", JsonSerializer.Serialize(update));
        Assert.DoesNotContain("Hidden", JsonSerializer.Serialize(update));
    }

    [Fact]
    public async Task Hub_rejects_malformed_tracking_numbers_and_caps_anonymous_subscriptions()
    {
        fixture.SkipIfUnavailable();
        var server = fixture.Factory.Server;
        await using var hub = new HubConnectionBuilder()
            .WithUrl(new Uri(server.BaseAddress, TrackingHubContract.Path), o =>
            {
                o.HttpMessageHandlerFactory = _ => server.CreateHandler();
                o.Transports = Microsoft.AspNetCore.Http.Connections.HttpTransportType.LongPolling;
            })
            .Build();
        await hub.StartAsync(ct);

        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync(TrackingHubContract.Subscribe, "not valid!", ct));

        // Subscribing to unknown numbers succeeds silently (no existence oracle) until the per-connection cap.
        for (var i = 0; i < 20; i++)
            await hub.InvokeAsync(TrackingHubContract.Subscribe, $"CRX1999{i:D6}", ct);
        await Assert.ThrowsAsync<HubException>(() => hub.InvokeAsync(TrackingHubContract.Subscribe, "CRX1999999999", ct));
    }
}

public sealed class TrackingEnumerationGuardTests(StrictThrottleApiFixture fixture) : IClassFixture<StrictThrottleApiFixture>
{
    [Fact]
    public async Task Repeated_not_found_lookups_are_throttled_with_retry_after()
    {
        fixture.SkipIfUnavailable();
        var ct = TestContext.Current.CancellationToken;
        using var anonymous = fixture.CreatePublicClient();

        for (var i = 1; i <= 3; i++)
            Assert.Equal(HttpStatusCode.NotFound, (await anonymous.GetAsync($"/api/v1/tracking/CRX1999{i:D6}", ct)).StatusCode);

        var blocked = await anonymous.GetAsync("/api/v1/tracking/CRX1999000004", ct);

        Assert.Equal(HttpStatusCode.TooManyRequests, blocked.StatusCode);
        Assert.NotNull(blocked.Headers.RetryAfter?.Delta);
        using var problem = JsonDocument.Parse(await blocked.Content.ReadAsStringAsync(ct));
        Assert.Equal(TrackingProblemCodes.RateLimited, problem.RootElement.GetProperty("code").GetString());
    }
}
