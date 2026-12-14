using System.Buffers.Binary;
using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Delivery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CourierTracking.IntegrationTests;

/// <summary>Shared calls for the Phase 6 API tests.</summary>
public abstract class DeliveryApiTestBase(ApiFixture fixture)
{
    protected readonly ApiFixture Fixture = fixture;
    protected readonly CancellationToken Ct = TestContext.Current.CancellationToken;

    protected HttpClient Admin() => Fixture.CreateStaffClient(Fixture.AdminId, "Admin");
    protected HttpClient GgnManager() => Fixture.CreateStaffClient(Fixture.ManagerId, "BranchManager");
    protected HttpClient JprManager() => Fixture.CreateStaffClient(Fixture.OtherManagerId, "BranchManager");
    protected HttpClient GgnAgent() => Fixture.CreateStaffClient(Fixture.DeliveryAgentId, "DeliveryAgent");
    protected HttpClient JprAgent() => Fixture.CreateStaffClient(Fixture.OtherAgentId, "DeliveryAgent");

    protected async Task<ShipmentListItemDto> BookAsync(HttpClient client, string paymentMode = "Prepaid", decimal cod = 0m)
    {
        var response = await client.PostAsJsonAsync("/api/v1/shipments", Fixture.ShipmentForm(paymentMode: paymentMode, cod: cod), Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(Ct))!;
    }

    protected async Task<ShipmentDetailsDto> DetailsAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<ShipmentDetailsDto>($"/api/v1/shipments/{id}", Ct))!;

    protected Task<HttpResponseMessage> PostAsync<T>(HttpClient client, string url, T body) => client.PostAsJsonAsync(url, body, Ct);

    protected async Task OkAsync(Task<HttpResponseMessage> call, HttpStatusCode expected = HttpStatusCode.NoContent)
    {
        using var response = await call;
        Assert.True(response.StatusCode == expected, $"{response.RequestMessage?.RequestUri}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
    }

    protected async Task<string> ProblemDetailAsync(HttpResponseMessage response, HttpStatusCode expected)
    {
        var body = await response.Content.ReadAsStringAsync(Ct);
        Assert.True(response.StatusCode == expected, $"Expected {expected}, got {(int)response.StatusCode}: {body}");
        return JsonDocument.Parse(body).RootElement.GetProperty("detail").GetString() ?? "";
    }

    protected Task Op<T>(HttpClient client, Guid id, string action, T body) => OkAsync(PostAsync(client, $"/api/v1/shipments/{id}/{action}", body));

    protected Task Scan(HttpClient client, Guid id, string action) => Op(client, id, action, new ShipmentTransitionRequest("Gurugram", "Scan"));

    protected Task AssignAsync(HttpClient client, Guid id, string? agentId, string? staffId = null) =>
        OkAsync(client.PutAsJsonAsync($"/api/v1/shipments/{id}/assignment", new AssignShipmentRequest(staffId, agentId, null), Ct));

    /// <summary>Assigns the branch pickup staff and records the pickup.</summary>
    protected async Task PickUpAsync(HttpClient manager, Guid id)
    {
        await AssignAsync(manager, id, null, Fixture.PickupStaffId);
        await Scan(manager, id, "pickup");
    }

    /// <summary>Booked → picked up → dispatched at Gurugram (delivered by the same branch), agent assigned.</summary>
    protected async Task<ShipmentListItemDto> ReadyForDeliveryAsync(string paymentMode = "Prepaid", decimal cod = 0m)
    {
        using var manager = GgnManager();
        var s = await BookAsync(manager, paymentMode, cod);
        await PickUpAsync(manager, s.Id);
        await Scan(manager, s.Id, "dispatch");
        await AssignAsync(manager, s.Id, Fixture.DeliveryAgentId, Fixture.PickupStaffId);
        return s;
    }

    protected async Task<PodFileDto> UploadAsync(HttpClient client, Guid shipmentId, string kind, byte[] content, string fileName = "proof.png")
    {
        using var response = await UploadRawAsync(client, shipmentId, kind, content, fileName);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<PodFileDto>(Ct))!;
    }

    protected Task<HttpResponseMessage> UploadRawAsync(HttpClient client, Guid shipmentId, string kind, byte[] content, string fileName = "proof.png")
    {
        var form = new MultipartFormDataContent { { new StringContent(kind), "kind" } };
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream"); // the server decides by the bytes
        form.Add(file, "file", fileName);
        return client.PostAsync($"/api/v1/shipments/{shipmentId}/pod-files", form, Ct);
    }

    /// <summary>A valid 2x2 PNG with a location text chunk that must not survive upload.</summary>
    protected static byte[] PngWithLocation()
    {
        using var ms = new MemoryStream();
        ms.Write([0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]);
        var ihdr = new byte[13];
        BinaryPrimitives.WriteUInt32BigEndian(ihdr, 2);
        BinaryPrimitives.WriteUInt32BigEndian(ihdr.AsSpan(4), 2);
        ihdr[8] = 8; ihdr[9] = 0; // 8-bit greyscale
        Chunk(ms, "IHDR", ihdr);
        Chunk(ms, "tEXt", Encoding.ASCII.GetBytes("GPS\0" + "28.4595N 77.0266E"));
        using (var raw = new MemoryStream())
        {
            using (var z = new ZLibStream(raw, CompressionLevel.Optimal, leaveOpen: true)) z.Write([0, 10, 200, 0, 200, 10]);
            Chunk(ms, "IDAT", raw.ToArray());
        }
        Chunk(ms, "IEND", []);
        return ms.ToArray();

        static void Chunk(Stream s, string type, byte[] data)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(buffer, (uint)data.Length);
            s.Write(buffer);
            var typed = Encoding.ASCII.GetBytes(type).Concat(data).ToArray();
            s.Write(typed);
            var c = 0xFFFFFFFFu;
            foreach (var b in typed)
            {
                c ^= b;
                for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            BinaryPrimitives.WriteUInt32BigEndian(buffer, c ^ 0xFFFFFFFFu);
            s.Write(buffer);
        }
    }
}

/// <summary>Phase 6: pickups, manifests between branches, delivery runs, attempts, proof of delivery, exceptions and returns.</summary>
public sealed class DeliveryOperationsApiTests(ApiFixture fixture) : DeliveryApiTestBase(fixture), IClassFixture<ApiFixture>
{
    // ------------------------------------------------------------------ pickups

    [Fact]
    public async Task Pickup_queue_bulk_schedule_and_failed_pickup()
    {
        Fixture.SkipIfUnavailable();
        using var manager = GgnManager();
        var a = await BookAsync(manager);
        var b = await BookAsync(manager);

        var queue = (await manager.GetFromJsonAsync<OperationsQueueDto>($"/api/v1/operations/queue?queue=pickups&search={a.TrackingNumber}", Ct))!;
        Assert.Contains(queue.Items, i => i.Id == a.Id);

        var when = DateTime.UtcNow.AddHours(3);
        using (var r = await PostAsync(manager, "/api/v1/operations/pickups/schedule", new SchedulePickupsRequest(Fixture.PickupStaffId, when, [a.Id, b.Id])))
            Assert.Equal(2, (await r.Content.ReadFromJsonAsync<BulkResultDto>(Ct))!.Updated);
        Assert.Equal("PickupScheduled", (await DetailsAsync(manager, a.Id)).Status);

        // The assigned staff member now sees and operates the pickup.
        using var staff = Fixture.CreateStaffClient(Fixture.PickupStaffId, "Staff");
        await Op(staff, a.Id, "pickup-failed", new PickupFailureRequest("Gurugram", "PremisesClosed", "Shutter down"));
        var details = await DetailsAsync(staff, a.Id);
        Assert.Equal("PickupFailed", details.Status);
        var attempt = Assert.Single(details.Operations!.PickupAttempts);
        Assert.Equal("Failed", attempt.Outcome);
        Assert.Equal("Shutter down", attempt.Note);

        // Scheduling staff from another branch is refused.
        using var wrong = await PostAsync(manager, "/api/v1/operations/pickups/schedule", new SchedulePickupsRequest(Fixture.OtherBranchStaffId, when, [b.Id]));
        Assert.True(wrong.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, await wrong.Content.ReadAsStringAsync(Ct));

        // Unknown reason codes are validation errors, not 500s.
        using var bad = await PostAsync(staff, $"/api/v1/shipments/{a.Id}/pickup-failed", new PickupFailureRequest("Gurugram", "Aliens"));
        Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    // ------------------------------------------------------------------ manifests and custody

    [Fact]
    public async Task Manifest_moves_custody_to_the_receiving_branch()
    {
        Fixture.SkipIfUnavailable();
        using var ggn = GgnManager();
        using var jpr = JprManager();
        var s = await BookAsync(ggn);
        await PickUpAsync(ggn, s.Id);
        await Scan(ggn, s.Id, "receive");

        using var created = await PostAsync(ggn, "/api/v1/manifests", new CreateManifestRequest(Fixture.OtherBranchId, VehicleNumber: "hr26 ab 1234", DriverName: "Ravi"));
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var manifest = (await created.Content.ReadFromJsonAsync<ManifestSummaryDto>(Ct))!;
        Assert.Matches(@"^MF-\d{8}-\d{3}$", manifest.Number);
        Assert.Equal("HR26 AB 1234", manifest.VehicleNumber);

        var candidates = (await ggn.GetFromJsonAsync<List<ManifestCandidateDto>>($"/api/v1/manifests/{manifest.Id}/candidates", Ct))!;
        Assert.Contains(candidates, c => c.ShipmentId == s.Id);

        // The destination manager cannot load the origin's manifest.
        using (var denied = await PostAsync(jpr, $"/api/v1/manifests/{manifest.Id}/items", new ManifestScanRequest(s.TrackingNumber)))
            Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);

        await OkAsync(PostAsync(ggn, $"/api/v1/manifests/{manifest.Id}/items", new ManifestScanRequest(s.TrackingNumber.ToLowerInvariant())), HttpStatusCode.OK);

        // A second manifest cannot take the same shipment, and a loaded shipment cannot be dispatched directly or cancelled.
        using (var second = await PostAsync(ggn, "/api/v1/manifests", new CreateManifestRequest(Fixture.OtherBranchId)))
        {
            var other = (await second.Content.ReadFromJsonAsync<ManifestSummaryDto>(Ct))!;
            using var dup = await PostAsync(ggn, $"/api/v1/manifests/{other.Id}/items", new ManifestScanRequest(s.TrackingNumber));
            Assert.Contains("already on manifest", await ProblemDetailAsync(dup, HttpStatusCode.Conflict));
            await OkAsync(PostAsync(ggn, $"/api/v1/manifests/{other.Id}/cancel", new { }));
        }
        using (var direct = await PostAsync(ggn, $"/api/v1/shipments/{s.Id}/dispatch", new ShipmentTransitionRequest("Gurugram", "Direct")))
            Assert.Equal(HttpStatusCode.Conflict, direct.StatusCode);

        await OkAsync(PostAsync(ggn, $"/api/v1/manifests/{manifest.Id}/dispatch", new { }));
        Assert.Equal("InTransit", (await DetailsAsync(ggn, s.Id)).Status);

        // The receiving manager sees the inbound shipment before it arrives, but the origin cannot receive it.
        Assert.Equal("InTransit", (await DetailsAsync(jpr, s.Id)).Status);
        using (var wrongSide = await PostAsync(ggn, $"/api/v1/manifests/{manifest.Id}/receive", new ManifestScanRequest(s.TrackingNumber)))
            Assert.Equal(HttpStatusCode.Forbidden, wrongSide.StatusCode);

        using var received = await PostAsync(jpr, $"/api/v1/manifests/{manifest.Id}/receive", new ManifestScanRequest(s.TrackingNumber));
        var scan = (await received.Content.ReadFromJsonAsync<ManifestScanResultDto>(Ct))!;
        Assert.True(scan.ManifestClosed);
        Assert.Equal("Received", scan.Item.ItemStatus);

        var details = await DetailsAsync(jpr, s.Id);
        Assert.Equal("ArrivedAtDestination", details.Status);
        Assert.Equal(Fixture.OtherBranchId, details.Operations!.HandlingBranchId);
        Assert.Equal(Fixture.BranchId, details.BranchId);
        Assert.Contains(details.Operations.Manifests, m => m.Number == manifest.Number && m.ItemStatus == "Received");
        Assert.Contains(details.Operations.History, h => h.BranchCode == "JPR-IT" && h.Status == "ArrivedAtDestination");

        // Custody decides who operates: the booking branch can still view it but no longer act on it.
        Assert.Equal("ArrivedAtDestination", (await DetailsAsync(ggn, s.Id)).Status);
        using (var ggnAssign = await ggn.PutAsJsonAsync($"/api/v1/shipments/{s.Id}/assignment", new AssignShipmentRequest(null, Fixture.DeliveryAgentId, null), Ct))
            Assert.Equal(HttpStatusCode.Forbidden, ggnAssign.StatusCode);

        // The receiving branch runs the delivery with its own agent; an agent from another branch is refused.
        using (var foreign = await PostAsync(jpr, "/api/v1/operations/deliveries/start-run", new StartRunRequest(Fixture.DeliveryAgentId, [s.Id], "Jaipur")))
            Assert.True(foreign.StatusCode is HttpStatusCode.BadRequest or HttpStatusCode.Conflict, await foreign.Content.ReadAsStringAsync(Ct));
        using (var run = await PostAsync(jpr, "/api/v1/operations/deliveries/start-run", new StartRunRequest(Fixture.OtherAgentId, [s.Id], "Jaipur")))
            Assert.Equal(1, (await run.Content.ReadFromJsonAsync<StartRunResultDto>(Ct))!.Started);

        using var agent = JprAgent();
        var sheet = (await agent.GetFromJsonAsync<RunSheetDto>($"/api/v1/operations/run-sheet?agentId={Fixture.OtherAgentId}", Ct))!;
        Assert.Contains(sheet.Stops, x => x.TrackingNumber == s.TrackingNumber && x.Outcome == "Pending");
        // Agents only see their own run sheet.
        using (var others = await agent.GetAsync($"/api/v1/operations/run-sheet?agentId={Fixture.DeliveryAgentId}", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, others.StatusCode);

        await Op(agent, s.Id, "pod", new PodRequest("Vikram Rao", null, null, Relationship: "Self"));
        Assert.Equal("Delivered", (await DetailsAsync(jpr, s.Id)).Status);
    }

    [Fact]
    public async Task Missing_shipments_on_close_become_lost_and_public_tracking_stays_neutral()
    {
        Fixture.SkipIfUnavailable();
        using var ggn = GgnManager();
        using var jpr = JprManager();
        var arrives = await BookAsync(ggn);
        var missing = await BookAsync(ggn);
        foreach (var x in new[] { arrives, missing }) await PickUpAsync(ggn, x.Id);

        using var created = await PostAsync(ggn, "/api/v1/manifests", new CreateManifestRequest(Fixture.OtherBranchId));
        var manifest = (await created.Content.ReadFromJsonAsync<ManifestSummaryDto>(Ct))!;
        foreach (var x in new[] { arrives, missing })
            await OkAsync(PostAsync(ggn, $"/api/v1/manifests/{manifest.Id}/items", new ManifestScanRequest(x.TrackingNumber)), HttpStatusCode.OK);

        // Exceptions other than "lost" are refused while a shipment is loaded.
        using (var hold = await PostAsync(ggn, $"/api/v1/shipments/{missing.Id}/hold", new HoldRequest("OnHold", "Waiting for paperwork")))
            Assert.Equal(HttpStatusCode.Conflict, hold.StatusCode);

        await OkAsync(PostAsync(ggn, $"/api/v1/manifests/{manifest.Id}/dispatch", new { }));
        await OkAsync(PostAsync(jpr, $"/api/v1/manifests/{manifest.Id}/receive", new ManifestScanRequest(arrives.TrackingNumber)), HttpStatusCode.OK);

        using (var refuse = await PostAsync(jpr, $"/api/v1/manifests/{manifest.Id}/close", new CloseManifestRequest(false)))
            Assert.Equal(HttpStatusCode.Conflict, refuse.StatusCode);
        await OkAsync(PostAsync(jpr, $"/api/v1/manifests/{manifest.Id}/close", new CloseManifestRequest(true)));

        var lost = await DetailsAsync(ggn, missing.Id);
        Assert.Equal("Lost", lost.Status);
        Assert.Equal("InTransit", lost.Operations!.HeldFromStatus);

        using var anonymous = Fixture.CreatePublicClient();
        var json = await anonymous.GetStringAsync($"/api/v1/tracking/{missing.TrackingNumber}", Ct);
        var dto = JsonSerializer.Deserialize<PublicTrackingDto>(json, JsonSerializerOptions.Web)!;
        Assert.Equal("Under investigation", dto.StatusTitle);
        Assert.DoesNotContain(manifest.Number, json);
        Assert.DoesNotContain("Not received", json);

        var summary = (await jpr.GetFromJsonAsync<ManifestDetailsDto>($"/api/v1/manifests/{manifest.Id}", Ct))!;
        Assert.Equal(("Closed", 1, 1), (summary.Manifest.Status, summary.Manifest.Received, summary.Manifest.Missing));
    }

    // ------------------------------------------------------------------ attempts and returns

    [Fact]
    public async Task Failed_attempts_stop_at_the_maximum_and_the_return_must_reach_the_origin()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync();
        using var agent = GgnAgent();
        using var manager = GgnManager();

        for (var i = 1; i <= 3; i++)
        {
            await Scan(agent, s.Id, i == 1 ? "out-for-delivery" : "retry-delivery");
            await Op(agent, s.Id, "failed-delivery", new DeliveryFailureRequest("Gurugram", ReasonCode: "RecipientUnavailable", Note: $"Visit {i}"));
        }
        using (var fourth = await PostAsync(agent, $"/api/v1/shipments/{s.Id}/retry-delivery", new ShipmentTransitionRequest("Gurugram", "Again")))
            Assert.Contains("maximum of 3", await ProblemDetailAsync(fourth, HttpStatusCode.Conflict));

        var details = await DetailsAsync(manager, s.Id);
        Assert.Equal(3, details.Operations!.DeliveryAttempts.Count);
        Assert.All(details.Operations.DeliveryAttempts, a => Assert.Equal("Failed", a.Outcome));

        // Agents cannot start returns (hub operation); managers can.
        using (var agentReturn = await PostAsync(agent, $"/api/v1/shipments/{s.Id}/return", new ReturnRequest("MaxAttemptsReached")))
            Assert.Equal(HttpStatusCode.Forbidden, agentReturn.StatusCode);
        await Op(manager, s.Id, "return", new ReturnRequest("MaxAttemptsReached", "Three visits"));
        // Delivered by the booking branch, so it is already at the origin and can be handed back.
        await Op(manager, s.Id, "return-complete", new CompleteReturnRequest("Asha Kapoor"));

        var returned = await DetailsAsync(manager, s.Id);
        Assert.Equal("Returned", returned.Status);
        Assert.Equal("Asha Kapoor", returned.Operations!.ReturnReceivedBy);
        Assert.Equal("delivery attempts exhausted", returned.Operations.ReturnReason);
    }

    [Fact]
    public async Task Legacy_failed_delivery_body_is_still_accepted()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync();
        using var agent = GgnAgent();
        await Scan(agent, s.Id, "out-for-delivery");
        // Phase 5 clients send only { location, description }.
        await OkAsync(agent.PostAsJsonAsync($"/api/v1/shipments/{s.Id}/failed-delivery", new { location = "Gurugram", description = "Door locked" }, Ct));
        var attempt = Assert.Single((await DetailsAsync(agent, s.Id)).Operations!.DeliveryAttempts);
        Assert.Equal("other reason", attempt.FailureReason); // staff-facing wording
        Assert.Equal("Door locked", attempt.Note);
    }

    [Fact]
    public async Task Hold_and_resume_restore_the_previous_status_without_leaking_the_reason()
    {
        Fixture.SkipIfUnavailable();
        using var manager = GgnManager();
        var s = await BookAsync(manager);
        await PickUpAsync(manager, s.Id);
        await Op(manager, s.Id, "hold", new HoldRequest("AddressIssue", "Flat 4B does not exist per guard"));

        using var anonymous = Fixture.CreatePublicClient();
        var json = await anonymous.GetStringAsync($"/api/v1/tracking/{s.TrackingNumber}", Ct);
        Assert.Contains("Address issue", json);
        Assert.DoesNotContain("Flat 4B", json);

        var kpis = (await manager.GetFromJsonAsync<DashboardDto>("/api/v1/dashboard?period=last30", Ct))!.Kpis;
        Assert.True(kpis.Exceptions >= 1);

        await Op(manager, s.Id, "resume", new ResumeRequest("Address corrected with sender"));
        Assert.Equal("PickedUp", (await DetailsAsync(manager, s.Id)).Status);

        using (var bad = await PostAsync(manager, $"/api/v1/shipments/{s.Id}/hold", new HoldRequest("Delivered", "x")))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
    }

    // ------------------------------------------------------------------ proof of delivery

    [Fact]
    public async Task Proof_files_are_sanitized_private_and_attached_on_delivery()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync();
        using var agent = GgnAgent();
        using var manager = GgnManager();

        // Not out for delivery yet.
        using (var early = await UploadRawAsync(agent, s.Id, "Photo", PngWithLocation()))
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);

        await Scan(agent, s.Id, "out-for-delivery");
        var signature = await UploadAsync(agent, s.Id, "Signature", PngWithLocation(), "sig.png");
        var photo = await UploadAsync(agent, s.Id, "photo", PngWithLocation(), "door.jpg");
        Assert.Equal(("image/png", 2, 2, false), (photo.ContentType, photo.Width, photo.Height, photo.Attached));

        // Not an image, even with an image name.
        using (var svg = await UploadRawAsync(agent, s.Id, "Photo", "<svg onload=alert(1)>"u8.ToArray(), "x.png"))
            Assert.Equal(HttpStatusCode.BadRequest, svg.StatusCode);

        // Stored outside any web root, under a server-generated name, without the location text.
        using (var scopeHandle = Fixture.Factory.Services.CreateScope())
        {
            var db = scopeHandle.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = await db.ProofOfDeliveryFiles.AsNoTracking().SingleAsync(f => f.Id == photo.Id, Ct);
            Assert.Matches(@"^pod/\d{4}/\d{2}/[0-9a-f]{32}/[0-9a-f]{32}\.png$", row.StorageKey);
            var path = Path.Combine(Fixture.FileRoot, row.StorageKey);
            Assert.True(File.Exists(path));
            Assert.DoesNotContain("28.4595", Encoding.ASCII.GetString(await File.ReadAllBytesAsync(path, Ct)));
        }

        // Download: allowed for people who can see the shipment, with no caching or sniffing.
        using (var download = await manager.GetAsync($"/api/v1/shipments/{s.Id}/pod-files/{photo.Id}", Ct))
        {
            Assert.Equal(HttpStatusCode.OK, download.StatusCode);
            Assert.Equal("image/png", download.Content.Headers.ContentType?.MediaType);
            Assert.Contains("no-store", download.Headers.CacheControl?.ToString());
            Assert.Equal("nosniff", download.Headers.GetValues("X-Content-Type-Options").Single());
        }
        using (var stranger = JprAgent())
        using (var hidden = await stranger.GetAsync($"/api/v1/shipments/{s.Id}/pod-files/{photo.Id}", Ct))
            Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var anonymous = Fixture.CreatePublicClient())
        using (var anon = await anonymous.GetAsync($"/api/v1/shipments/{s.Id}/pod-files/{photo.Id}", Ct))
            Assert.Equal(HttpStatusCode.Unauthorized, anon.StatusCode);
        // Uploading for a shipment handled elsewhere is forbidden.
        using (var otherManager = JprManager())
        using (var foreign = await UploadRawAsync(otherManager, s.Id, "Photo", PngWithLocation()))
            Assert.True(foreign.StatusCode is HttpStatusCode.Forbidden or HttpStatusCode.NotFound);

        // A photo id passed as the signature is refused.
        using (var swapped = await PostAsync(agent, $"/api/v1/shipments/{s.Id}/pod", new PodRequest("Vikram Rao", null, null, SignatureFileId: photo.Id)))
            Assert.Equal(HttpStatusCode.BadRequest, swapped.StatusCode);

        await Op(agent, s.Id, "pod", new PodRequest("Vikram Rao", "Left with guard", null, Relationship: "Security", SignatureFileId: signature.Id, PhotoFileIds: [photo.Id]));

        var details = await DetailsAsync(manager, s.Id);
        Assert.Equal("Delivered", details.Status);
        Assert.Equal("Security", details.ProofOfDelivery!.Relationship);
        Assert.Equal(2, details.Operations!.PodFiles.Count(f => f.Attached));

        // Attached files cannot be deleted, and nothing more can be uploaded after delivery.
        using (var delete = await agent.DeleteAsync($"/api/v1/shipments/{s.Id}/pod-files/{photo.Id}", Ct))
            Assert.True(delete.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden, $"{delete.StatusCode}");
        using (var late = await UploadRawAsync(agent, s.Id, "Photo", PngWithLocation()))
            Assert.True(late.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.Forbidden, $"{late.StatusCode}");
    }

    [Fact]
    public async Task Cash_on_delivery_must_be_collected_in_full()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync("CashOnDelivery", 1250m);
        using var agent = GgnAgent();
        await Scan(agent, s.Id, "out-for-delivery");

        using (var none = await PostAsync(agent, $"/api/v1/shipments/{s.Id}/pod", new PodRequest("Vikram Rao", null, null)))
            Assert.Equal(HttpStatusCode.BadRequest, none.StatusCode);
        using (var shortPaid = await PostAsync(agent, $"/api/v1/shipments/{s.Id}/pod", new PodRequest("Vikram Rao", null, null, CodCollected: 1000m)))
            Assert.Contains("1250.00", await ProblemDetailAsync(shortPaid, HttpStatusCode.Conflict));

        await Op(agent, s.Id, "pod", new PodRequest("Vikram Rao", null, null, CodCollected: 1250m));
        Assert.Equal(1250m, (await DetailsAsync(agent, s.Id)).ProofOfDelivery!.CodCollected);
    }

    [Fact]
    public async Task Unused_proof_files_are_removed_by_the_cleanup_job()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync();
        using var agent = GgnAgent();
        await Scan(agent, s.Id, "out-for-delivery");
        var stale = await UploadAsync(agent, s.Id, "Photo", PngWithLocation());
        var fresh = await UploadAsync(agent, s.Id, "Photo", PngWithLocation());

        string staleKey;
        using (var scopeHandle = Fixture.Factory.Services.CreateScope())
        {
            var db = scopeHandle.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.ProofOfDeliveryFiles.Where(f => f.Id == stale.Id)
                .ExecuteUpdateAsync(u => u.SetProperty(f => f.UploadedUtc, DateTime.UtcNow.AddDays(-3)), Ct);
            staleKey = await db.ProofOfDeliveryFiles.Where(f => f.Id == stale.Id).Select(f => f.StorageKey).SingleAsync(Ct);
        }

        var cleanup = Fixture.Factory.Services.GetServices<IHostedService>().OfType<StagedPodFileCleanup>().Single();
        Assert.True(await cleanup.RunOnceAsync(Ct) >= 1);

        using (var scopeHandle = Fixture.Factory.Services.CreateScope())
        {
            var db = scopeHandle.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.False(await db.ProofOfDeliveryFiles.AnyAsync(f => f.Id == stale.Id, Ct));
            Assert.True(await db.ProofOfDeliveryFiles.AnyAsync(f => f.Id == fresh.Id, Ct));
        }
        Assert.False(File.Exists(Path.Combine(Fixture.FileRoot, staleKey)));
    }

    [Fact]
    public async Task Managers_can_list_every_manifest_destination_but_agents_cannot()
    {
        Fixture.SkipIfUnavailable();
        using var ggn = GgnManager();
        using var agent = GgnAgent();

        // A branch manager's branch list shows only their own branch, so manifests use this directory instead.
        var destinations = (await ggn.GetFromJsonAsync<List<BranchDirectoryDto>>("/api/v1/manifests/destinations", Ct))!;
        Assert.Contains(destinations, d => d.Id == Fixture.OtherBranchId);
        Assert.Contains(destinations, d => d.Id == Fixture.BranchId);

        using var denied = await agent.GetAsync("/api/v1/manifests/destinations", Ct);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
    }

    [Fact]
    public async Task Delivery_desk_queues_follow_custody()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync();
        using var ggn = GgnManager();
        using var jpr = JprManager();

        var ready = (await ggn.GetFromJsonAsync<OperationsQueueDto>($"/api/v1/operations/queue?queue=ready&search={s.TrackingNumber}", Ct))!;
        Assert.Contains(ready.Items, i => i.Id == s.Id);
        Assert.True(ready.Counts[OperationQueues.Ready] >= 1);

        var elsewhere = (await jpr.GetFromJsonAsync<OperationsQueueDto>($"/api/v1/operations/queue?queue=ready&search={s.TrackingNumber}", Ct))!;
        Assert.DoesNotContain(elsewhere.Items, i => i.Id == s.Id);

        using var invalid = await ggn.GetAsync("/api/v1/operations/queue?queue=everything", Ct);
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
    }
}

/// <summary>Delivery codes (OTP) for cash-on-delivery shipments.</summary>
public sealed class DeliveryOtpApiTests(OtpApiFixture fixture) : DeliveryApiTestBase(fixture), IClassFixture<OtpApiFixture>
{
    [Fact]
    public async Task Cod_delivery_needs_the_code_and_wrong_codes_are_counted()
    {
        Fixture.SkipIfUnavailable();
        var cod = await ReadyForDeliveryAsync("CashOnDelivery", 800m);
        using var agent = GgnAgent();
        await Scan(agent, cod.Id, "out-for-delivery");

        Assert.Equal(1, Fixture.OtpSender.CountFor(cod.TrackingNumber));
        var code = Fixture.OtpSender.LastCodeFor(cod.TrackingNumber);
        var wrong = code == "000000" ? "111111" : "000000";

        using (var missing = await PostAsync(agent, $"/api/v1/shipments/{cod.Id}/pod", new PodRequest("Vikram Rao", null, null, CodCollected: 800m)))
            Assert.Contains("not correct", await ProblemDetailAsync(missing, HttpStatusCode.Conflict));
        using (var bad = await PostAsync(agent, $"/api/v1/shipments/{cod.Id}/pod", new PodRequest("Vikram Rao", null, null, Otp: wrong, CodCollected: 800m)))
            Assert.Contains("3 attempt(s) left", await ProblemDetailAsync(bad, HttpStatusCode.Conflict));

        // The failed checks were committed even though the requests failed.
        var attempt = Assert.Single((await DetailsAsync(agent, cod.Id)).Operations!.DeliveryAttempts);
        Assert.True(attempt.OtpIssued);
        Assert.False(attempt.OtpVerified);
        using (var scopeHandle = Fixture.Factory.Services.CreateScope())
        {
            var db = scopeHandle.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(2, await db.DeliveryAttempts.Where(a => a.ShipmentId == cod.Id).Select(a => a.OtpFailedChecks).SingleAsync(Ct));
        }

        // Resending immediately is throttled.
        using (var tooSoon = await PostAsync(agent, $"/api/v1/shipments/{cod.Id}/otp/resend", new { }))
            Assert.Equal(HttpStatusCode.Conflict, tooSoon.StatusCode);

        await Op(agent, cod.Id, "pod", new PodRequest("Vikram Rao", null, null, Otp: code, CodCollected: 800m));
        var delivered = await DetailsAsync(agent, cod.Id);
        Assert.Equal("Delivered", delivered.Status);
        Assert.True(delivered.ProofOfDelivery!.OtpVerified);
    }

    [Fact]
    public async Task Prepaid_delivery_needs_no_code_in_cod_only_mode()
    {
        Fixture.SkipIfUnavailable();
        var prepaid = await ReadyForDeliveryAsync();
        using var agent = GgnAgent();
        await Scan(agent, prepaid.Id, "out-for-delivery");
        Assert.Equal(0, Fixture.OtpSender.CountFor(prepaid.TrackingNumber));
        await Op(agent, prepaid.Id, "pod", new PodRequest("Vikram Rao", null, null));
    }
}
