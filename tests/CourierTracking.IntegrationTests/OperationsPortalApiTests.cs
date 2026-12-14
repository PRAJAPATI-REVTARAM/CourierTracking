using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>Phase 5 operations API: booking details, edit/cancel rules, isolation, list/export, branches and staff.</summary>
public sealed class OperationsPortalApiTests(ApiFixture fixture) : IClassFixture<ApiFixture>
{
    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    private async Task<ShipmentListItemDto> BookAsync(HttpClient client, ShipmentFormRequest? form = null)
    {
        var response = await client.PostAsJsonAsync("/api/v1/shipments", form ?? fixture.ShipmentForm(), ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(ct));
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!;
    }

    private async Task<ShipmentDetailsDto> DetailsAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<ShipmentDetailsDto>($"/api/v1/shipments/{id}", ct))!;

    private async Task<JsonElement> ProblemAsync(HttpResponseMessage response) =>
        JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct)).RootElement;

    private async Task Operate(HttpClient client, Guid id, string action)
    {
        var response = await client.PostAsJsonAsync($"/api/v1/shipments/{id}/{action}", new ShipmentTransitionRequest("Gurugram", "Scan"), ct);
        Assert.True(response.StatusCode == HttpStatusCode.NoContent, $"{action}: {await response.Content.ReadAsStringAsync(ct)}");
    }

    [Fact]
    public async Task Booking_stores_full_details_and_calculates_weights()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");

        var created = await BookAsync(admin, fixture.ShipmentForm(paymentMode: "CashOnDelivery", cod: 1499.50m, expected: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3))));
        var d = await DetailsAsync(admin, created.Id);

        Assert.Equal("Express", d.ServiceType);
        Assert.Equal("PO-7781", d.ReferenceNumber);
        Assert.Equal("+91 98100 12345", d.Sender.Mobile);
        Assert.Equal("45 Civil Lines", d.Receiver.AddressLine1);
        Assert.Equal(9.6m, d.Package.VolumetricWeightKg);   // 40×30×20 cm × 2 ÷ 5000
        Assert.Equal(10m, d.Package.ChargeableWeightKg);    // rounded up to 0.5 kg
        Assert.Equal("CashOnDelivery", d.PaymentMode);
        Assert.Equal(1499.50m, d.CodAmount);
        Assert.Equal("Gurugram Test Hub", d.BranchName);
        Assert.True(d.CanEdit && d.CanEditRoute && d.CanCancel);
        Assert.False(string.IsNullOrEmpty(d.RowVersion));
        Assert.Equal(DateTimeKind.Utc, d.BookedUtc.Kind);
    }

    [Fact]
    public async Task Invalid_forms_return_field_level_validation_problems()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var form = fixture.ShipmentForm() with
        {
            Sender = fixture.ShipmentForm().Sender with { Mobile = "call me" },
            PaymentMode = "Prepaid", CodAmount = 250m,
            Package = fixture.ShipmentForm().Package with { HeightCm = null },
        };

        var response = await admin.PostAsJsonAsync("/api/v1/shipments", form, ct);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        var errors = (await ProblemAsync(response)).GetProperty("errors");
        Assert.True(errors.TryGetProperty("Sender.Mobile", out _));
        Assert.True(errors.TryGetProperty("CodAmount", out _));
        Assert.True(errors.TryGetProperty("Package.Dimensions", out _));

        var past = await admin.PostAsJsonAsync("/api/v1/shipments", fixture.ShipmentForm(expected: DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-3))), ct);
        Assert.Equal(HttpStatusCode.BadRequest, past.StatusCode);
    }

    [Fact]
    public async Task Edits_use_optimistic_concurrency_and_stop_after_pickup()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var created = await BookAsync(admin);
        var before = await DetailsAsync(admin, created.Id);

        var edit = fixture.ShipmentForm(receiver: "Vikram Rao Jr") with { ServiceType = "SameDay", RowVersion = before.RowVersion };
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/shipments/{created.Id}", edit, ct)).StatusCode);
        var after = await DetailsAsync(admin, created.Id);
        Assert.Equal("SameDay", after.ServiceType);
        Assert.Equal("Vikram Rao Jr", after.ReceiverName);
        Assert.Single(after.Events); // editing never touches tracking history

        // A second edit based on the old version is a conflict, not a silent overwrite.
        var stale = await admin.PutAsJsonAsync($"/api/v1/shipments/{created.Id}", edit with { ServiceType = "Economy" }, ct);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        Assert.Contains("changed by someone else", (await ProblemAsync(stale)).GetProperty("detail").GetString());

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/shipments/{created.Id}/assignment",
            new AssignShipmentRequest(fixture.PickupStaffId, fixture.DeliveryAgentId, null), ct)).StatusCode);
        await Operate(admin, created.Id, "pickup");
        var picked = await DetailsAsync(admin, created.Id);
        Assert.False(picked.CanEdit);
        var afterPickup = await admin.PutAsJsonAsync($"/api/v1/shipments/{created.Id}", edit with { RowVersion = picked.RowVersion }, ct);
        Assert.Equal(HttpStatusCode.Conflict, afterPickup.StatusCode);
    }

    [Fact]
    public async Task Invalid_status_changes_return_409_problem_details_instead_of_500()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var created = await BookAsync(admin);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/shipments/{created.Id}/assignment",
            new AssignShipmentRequest(fixture.PickupStaffId, fixture.DeliveryAgentId, null), ct)).StatusCode);

        var response = await admin.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/out-for-delivery", new ShipmentTransitionRequest("Jaipur", "Too early"), ct);

        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Contains("Only shipments at the delivery branch can go out for delivery", (await ProblemAsync(response)).GetProperty("detail").GetString());
    }

    [Fact]
    public async Task Managers_can_cancel_with_an_internal_reason_that_never_reaches_public_tracking()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var staff = fixture.CreateStaffClient(fixture.PickupStaffId, "Staff");
        var created = await BookAsync(admin);

        var forbidden = await staff.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/cancel", new CancelShipmentRequest("Staff cannot cancel"), ct);
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await manager.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/cancel", new CancelShipmentRequest(" "), ct)).StatusCode);

        var cancelled = await manager.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/cancel", new CancelShipmentRequest("Customer disputed charges with Mr Mehta"), ct);
        Assert.Equal(HttpStatusCode.NoContent, cancelled.StatusCode);

        var d = await DetailsAsync(admin, created.Id);
        Assert.Equal("Cancelled", d.Status);
        Assert.Equal("Customer disputed charges with Mr Mehta", d.CancellationReason);
        Assert.False(d.CanCancel || d.CanEdit);
        Assert.Equal(2, d.Events.Count);

        var json = await fixture.CreatePublicClient().GetStringAsync($"/api/v1/tracking/{created.TrackingNumber}", ct);
        Assert.Contains("\"status\":\"Cancelled\"", json);
        Assert.DoesNotContain("Mehta", json);
        Assert.DoesNotContain("disputed", json);

        var again = await manager.PostAsJsonAsync($"/api/v1/shipments/{created.Id}/cancel", new CancelShipmentRequest("Twice"), ct);
        Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
    }

    [Fact]
    public async Task Branch_isolation_applies_to_lists_details_and_operations()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var jaipurStaff = fixture.CreateStaffClient(fixture.OtherBranchStaffId, "Staff");
        var own = await BookAsync(admin, fixture.ShipmentForm(receiver: "Isolation Own"));
        var other = await BookAsync(admin, fixture.ShipmentForm(receiver: "Isolation Other", branchId: fixture.OtherBranchId));

        var list = await manager.GetFromJsonAsync<PagedShipmentsDto>("/api/v1/shipments?search=Isolation&pageSize=100", ct);
        Assert.Contains(list!.Items, x => x.Id == own.Id);
        Assert.DoesNotContain(list.Items, x => x.Id == other.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync($"/api/v1/shipments/{other.Id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsJsonAsync($"/api/v1/shipments/{other.Id}/cancel", new CancelShipmentRequest("Not mine"), ct)).StatusCode);

        // Staff see only shipments where they are the assigned pickup staff.
        var staffList = await jaipurStaff.GetFromJsonAsync<PagedShipmentsDto>("/api/v1/shipments?search=Isolation", ct);
        Assert.Empty(staffList!.Items);

        // Branch managers book into their own branch whatever the form says.
        var managerBooking = await BookAsync(manager, fixture.ShipmentForm(receiver: "Isolation Manager", branchId: fixture.OtherBranchId));
        Assert.Equal(fixture.BranchId, (await DetailsAsync(admin, managerBooking.Id)).BranchId);
    }

    [Fact]
    public async Task List_supports_search_filters_sorting_and_csv_export()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var tag = $"ListTag{Guid.NewGuid():N}"[..14];
        var a = await BookAsync(admin, fixture.ShipmentForm(receiver: $"{tag} Alpha"));
        var b = await BookAsync(admin, fixture.ShipmentForm(receiver: $"{tag} Bravo") with { ServiceType = "Economy" });
        var injected = await BookAsync(admin, fixture.ShipmentForm(sender: "=HYPERLINK(\"http://evil\")", receiver: $"{tag} Charlie"));

        var byReceiverDesc = await admin.GetFromJsonAsync<PagedShipmentsDto>($"/api/v1/shipments?search={tag}&sort=receiver&descending=true", ct);
        Assert.Equal([injected.Id, b.Id, a.Id], byReceiverDesc!.Items.Select(x => x.Id));
        Assert.All(byReceiverDesc.Items, x => Assert.Equal("GGN-IT", x.BranchCode));

        var economy = await admin.GetFromJsonAsync<PagedShipmentsDto>($"/api/v1/shipments?search={tag}&serviceType=economy", ct);
        Assert.Equal([b.Id], economy!.Items.Select(x => x.Id));

        var byNumber = await admin.GetFromJsonAsync<PagedShipmentsDto>($"/api/v1/shipments?search={a.TrackingNumber.ToLowerInvariant().Insert(3, "-")}", ct);
        Assert.Contains(byNumber!.Items, x => x.Id == a.Id); // pasted, hyphenated numbers are normalised

        // Overdue: move one expected date into the past directly in the database.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var yesterday = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-2));
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET ExpectedDeliveryDate = {yesterday} WHERE Id = {a.Id}", ct);
        }
        var delayed = await admin.GetFromJsonAsync<PagedShipmentsDto>($"/api/v1/shipments?search={tag}&delayed=true", ct);
        var late = Assert.Single(delayed!.Items);
        Assert.Equal(a.Id, late.Id);
        Assert.True(late.IsDelayed);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/shipments?sort=password", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/shipments?from=12/01/2026", ct)).StatusCode);

        var export = await admin.GetAsync($"/api/v1/shipments/export?search={tag}&sort=receiver", ct);
        Assert.Equal(HttpStatusCode.OK, export.StatusCode);
        Assert.Equal("text/csv", export.Content.Headers.ContentType?.MediaType);
        var csv = (await export.Content.ReadAsStringAsync(ct)).TrimStart('﻿');
        var lines = csv.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.StartsWith("Tracking number,", lines[0]);
        Assert.Equal(4, lines.Length);
        Assert.Contains("\"'=HYPERLINK(\"\"http://evil\"\")\"", csv); // formula neutralised with a leading apostrophe
        Assert.DoesNotContain("Civil Lines", csv);                    // full addresses are not exported

        var selected = await admin.GetStringAsync($"/api/v1/shipments/export?search={tag}&ids={b.Id}", ct);
        Assert.Equal(2, selected.Split("\r\n", StringSplitOptions.RemoveEmptyEntries).Length);
    }

    [Fact]
    public async Task Branches_can_be_created_edited_and_are_protected_from_unsafe_deactivation()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        var code = $"T{Random.Shared.Next(1000, 9999)}";

        var create = await admin.PostAsJsonAsync("/api/v1/branches", new CreateBranchRequest(code, "Test Hub", fixture.DestinationCityId, "Plot 9, RIICO", "Hub", null, "+91 141 400 1234", "Mon–Sat 09:00–19:00"), ct);
        Assert.Equal(HttpStatusCode.Created, create.StatusCode);
        var branch = (await create.Content.ReadFromJsonAsync<BranchDto>(ct))!;
        Assert.Equal("Hub", branch.Type);
        Assert.Equal("302001", branch.PostalCode); // defaulted from the city master

        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync("/api/v1/branches", new CreateBranchRequest(code.ToLowerInvariant(), "Duplicate", fixture.DestinationCityId, "x"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/branches", new CreateBranchRequest("bad code!", "", fixture.DestinationCityId, ""), ct)).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/branches/{branch.Id}",
            new UpdateBranchRequest("Jaipur Sorting Hub", "Hub", fixture.DestinationCityId, "Plot 9, RIICO", "302013", null, "24×7"), ct)).StatusCode);

        await BookAsync(admin, fixture.ShipmentForm(branchId: branch.Id));
        var details = await admin.GetFromJsonAsync<BranchDetailsDto>($"/api/v1/branches/{branch.Id}", ct);
        Assert.Equal("Jaipur Sorting Hub", details!.Branch.Name);
        Assert.Equal(1, details.Inventory.Single(x => x.Status == "Booked").Count);
        Assert.Equal(1, details.Last30Days.Booked);

        var deactivate = await admin.PatchAsync($"/api/v1/branches/{branch.Id}/active?active=false", null, ct);
        Assert.Equal(HttpStatusCode.Conflict, deactivate.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.GetAsync($"/api/v1/branches/{branch.Id}", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await manager.GetAsync($"/api/v1/branches/{fixture.BranchId}", ct)).StatusCode);
    }

    [Fact]
    public async Task Staff_changes_are_guarded_and_locking_revokes_api_access()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        var email = $"temp.{Guid.NewGuid():N}@courier.test";

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync("/api/v1/staff",
            new CreateStaffRequest("Short Pass", email, "Short1!", "Staff", fixture.BranchId), ct)).StatusCode); // 12+ characters required
        var created = await admin.PostAsJsonAsync("/api/v1/staff", new CreateStaffRequest("Temp Agent", email, "Temporary-Pa55word!", "DeliveryAgent", fixture.BranchId), ct);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var id = (await created.Content.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("id").GetString()!;

        using var agent = fixture.CreateStaffClient(id, "DeliveryAgent");
        Assert.Equal(HttpStatusCode.OK, (await agent.GetAsync("/api/v1/shipments", ct)).StatusCode);

        // Busy staff cannot change role or branch until their work is reassigned.
        var shipment = await BookAsync(admin);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/shipments/{shipment.Id}/assignment", new AssignShipmentRequest(null, id, null), ct)).StatusCode);
        var busy = await admin.PutAsJsonAsync($"/api/v1/staff/{id}", new UpdateStaffRequest("Temp Agent", "Staff", fixture.BranchId), ct);
        Assert.Equal(HttpStatusCode.Conflict, busy.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/staff/{id}", new UpdateStaffRequest("Temp Agent Renamed", "DeliveryAgent", fixture.BranchId), ct)).StatusCode);

        var team = await admin.GetFromJsonAsync<List<StaffDto>>($"/api/v1/staff?search=Renamed", ct);
        var member = Assert.Single(team!);
        Assert.Equal(["DeliveryAgent"], member.Roles);
        Assert.Equal(1, member.ActiveAssignments);

        // Locking revokes the API token immediately (security stamp check).
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/staff/{id}/lock", new SetStaffLockRequest(true), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/shipments", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/staff/{id}/lock", new SetStaffLockRequest(false), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await agent.GetAsync("/api/v1/shipments", ct)).StatusCode); // old token stays revoked
        using var signedInAgain = fixture.CreateStaffClient(id, "DeliveryAgent");
        Assert.Equal(HttpStatusCode.OK, (await signedInAgain.GetAsync("/api/v1/shipments", ct)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync($"/api/v1/staff/{id}/reset-password", new ResetStaffPasswordRequest("weak"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, (await admin.PostAsJsonAsync($"/api/v1/staff/{id}/reset-password", new ResetStaffPasswordRequest("Another-Strong-Pa55!"), ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await signedInAgain.GetAsync("/api/v1/shipments", ct)).StatusCode);

        // Administrator accounts (including your own) are out of scope for staff management; managers are read-only.
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.PostAsJsonAsync($"/api/v1/staff/{fixture.AdminId}/lock", new SetStaffLockRequest(true), ct)).StatusCode);
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        Assert.Equal(HttpStatusCode.Forbidden, (await manager.PostAsJsonAsync($"/api/v1/staff/{id}/lock", new SetStaffLockRequest(true), ct)).StatusCode);
        var managerTeam = await manager.GetFromJsonAsync<List<StaffDto>>("/api/v1/staff", ct);
        Assert.All(managerTeam!, s => Assert.Equal(fixture.BranchId, s.BranchId));
    }

    [Fact]
    public async Task Tokens_without_a_security_stamp_are_rejected()
    {
        fixture.SkipIfUnavailable();
        using var client = fixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new("Bearer", ApiFixture.CreateToken(fixture.AdminId, null, "Admin"));
        Assert.Equal(HttpStatusCode.Unauthorized, (await client.GetAsync("/api/v1/shipments", ct)).StatusCode);
    }
}

/// <summary>Dashboard figures need a database with known contents, so this class gets its own.</summary>
public sealed class DashboardApiTests(DashboardApiTests.Fixture fixture) : IClassFixture<DashboardApiTests.Fixture>
{
    public sealed class Fixture : ApiFixture;

    private readonly CancellationToken ct = TestContext.Current.CancellationToken;

    [Fact]
    public async Task Dashboard_reports_period_and_snapshot_figures_scoped_by_branch()
    {
        fixture.SkipIfUnavailable();
        using var admin = fixture.CreateStaffClient(fixture.AdminId, "Admin");
        using var manager = fixture.CreateStaffClient(fixture.ManagerId, "BranchManager");
        using var agent = fixture.CreateStaffClient(fixture.DeliveryAgentId, "DeliveryAgent");
        var future = DateOnly.FromDateTime(DateTime.UtcNow.AddDays(5));

        async Task<Guid> Book(ShipmentFormRequest form)
        {
            var r = await admin.PostAsJsonAsync("/api/v1/shipments", form, ct);
            Assert.Equal(HttpStatusCode.Created, r.StatusCode);
            return (await r.Content.ReadFromJsonAsync<ShipmentListItemDto>(ct))!.Id;
        }
        async Task Step(HttpClient c, Guid id, string action) =>
            Assert.Equal(HttpStatusCode.NoContent, (await c.PostAsJsonAsync($"/api/v1/shipments/{id}/{action}", new ShipmentTransitionRequest("Jaipur", "Scan"), ct)).StatusCode);

        var delivered = await Book(fixture.ShipmentForm(expected: future));
        var failed = await Book(fixture.ShipmentForm(expected: future));
        var cod = await Book(fixture.ShipmentForm(paymentMode: "CashOnDelivery", cod: 500m));
        await Book(fixture.ShipmentForm(receiver: "Other branch", branchId: fixture.OtherBranchId));

        foreach (var id in new[] { delivered, failed })
        {
            Assert.Equal(HttpStatusCode.NoContent, (await admin.PutAsJsonAsync($"/api/v1/shipments/{id}/assignment", new AssignShipmentRequest(fixture.PickupStaffId, fixture.DeliveryAgentId, null), ct)).StatusCode);
            await Step(admin, id, "pickup");
            await Step(admin, id, "dispatch");
            await Step(agent, id, "out-for-delivery");
        }
        Assert.Equal(HttpStatusCode.NoContent, (await agent.PostAsJsonAsync($"/api/v1/shipments/{delivered}/pod", new PodRequest("Receiver", null, null), ct)).StatusCode);
        await Step(agent, failed, "failed-delivery");

        // One active shipment is overdue.
        await using (var scope = fixture.Factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE dbo.Shipments SET ExpectedDeliveryDate = {DateOnly.FromDateTime(DateTime.UtcNow.AddDays(-3))} WHERE Id = {cod}", ct);
        }

        var all = (await admin.GetFromJsonAsync<DashboardDto>("/api/v1/dashboard?period=today", ct))!;
        Assert.Equal("today", all.Period);
        Assert.Equal(4, all.Kpis.TotalShipments);
        Assert.Equal(4, all.Kpis.Bookings);
        Assert.Equal(2, all.Kpis.PendingPickup);
        Assert.Equal(1, all.Kpis.Delivered);
        Assert.Equal(1, all.Kpis.FailedDeliveryAttempts);
        Assert.Equal(50.0, all.Kpis.DeliveryAttemptSuccessRate);
        Assert.Equal(1, all.Kpis.Delayed);
        Assert.Equal(500m, all.Kpis.CodInPipeline);
        Assert.Equal(100.0, all.Kpis.SlaCompliance); // delivered before its expected date
        Assert.Equal(1, all.Kpis.SlaMeasured);
        Assert.Equal(2, all.Kpis.ActiveBranches);
        Assert.Equal(4, Assert.Single(all.Daily).Booked);
        Assert.Equal(1, all.Daily[0].Delivered);
        Assert.Equal("Jaipur, Rajasthan, India", all.TopDestinations[0].City);
        Assert.Equal(2, all.Branches.Count);
        Assert.Equal(cod, Assert.Single(all.DelayedAlerts).Id);

        var mine = (await manager.GetFromJsonAsync<DashboardDto>("/api/v1/dashboard?period=last7", ct))!;
        Assert.Equal(3, mine.Kpis.TotalShipments); // the other branch's booking is excluded
        Assert.Equal("Gurugram Test Hub", mine.BranchName);
        Assert.Equal(7, mine.Daily.Count);
        Assert.Empty(mine.Branches);

        var otherBranchOnly = (await manager.GetFromJsonAsync<DashboardDto>($"/api/v1/dashboard?branchId={fixture.OtherBranchId}", ct))!;
        Assert.Equal(3, otherBranchOnly.Kpis.TotalShipments); // managers cannot widen their scope

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.GetAsync("/api/v1/dashboard?period=custom&from=2026-12-10&to=2026-12-01", ct)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await agent.GetAsync("/api/v1/dashboard", ct)).StatusCode);
    }
}
