using System.Net;
using System.Net.Http.Json;
using CourierTracking.Application.Features.Notifications;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Notifications;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace CourierTracking.IntegrationTests;

/// <summary>Shared set-up for the Phase 7 tests: billing settings, a rate card and the default message templates.</summary>
public abstract class BillingApiTestBase(ApiFixture fixture) : DeliveryApiTestBase(fixture)
{
    protected HttpClient GgnStaff() => Fixture.CreateStaffClient(Fixture.PickupStaffId, "Staff");

    /// <summary>GST 18% split inside Haryana (the Gurugram test branch's state), 12.5% fuel, 2% COD fee (min 40), Express national card.</summary>
    protected async Task ConfigureBillingAsync()
    {
        using var admin = Admin();
        var haryana = await WithDbAsync(db => db.States.Where(s => s.Code == "HR").Select(s => s.Id).SingleAsync(Ct));
        var current = (await admin.GetFromJsonAsync<BillingSettingsDto>("/api/v1/billing/settings", Ct))!;
        await OkAsync(admin.PutAsJsonAsync("/api/v1/billing/settings", new UpdateBillingSettingsRequest(12.5m, 2m, 40m, "GST", 18m, true,
            "CourierX Test Logistics", "06AABCC1234D1Z5", "Sector 44, Gurugram", haryana, 15, "Thank you.", current.RowVersion), Ct), HttpStatusCode.OK);
        var cards = (await admin.GetFromJsonAsync<List<RateCardDto>>("/api/v1/billing/rate-cards", Ct))!;
        if (!cards.Any(c => c.ServiceType == "Express" && c.Zone == "National"))
            await OkAsync(PostAsync(admin, "/api/v1/billing/rate-cards", new SaveRateCardRequest("Express", "National", 0.5m, 130m, 0.5m, 65m, 130m, true)), HttpStatusCode.Created);
    }

    protected async Task<T> WithDbAsync<T>(Func<AppDbContext, Task<T>> work)
    {
        await using var scope = Fixture.Factory.Services.CreateAsyncScope();
        return await work(scope.ServiceProvider.GetRequiredService<AppDbContext>());
    }

    protected async Task SeedTemplatesAsync()
    {
        await WithDbAsync(async db => { await DefaultNotificationTemplates.SeedAsync(db, Ct); return 0; });
        Fixture.Factory.Services.GetRequiredService<NotificationTemplateCache>().Invalidate();
    }

    protected Task<int> DispatchAsync() =>
        Fixture.Factory.Services.GetServices<IHostedService>().OfType<NotificationDispatcher>().Single().RunOnceAsync(Ct);

    protected Task<List<NotificationMessage>> MessagesAsync(Guid shipmentId) =>
        WithDbAsync(db => db.NotificationMessages.AsNoTracking().Where(m => m.ShipmentId == shipmentId).ToListAsync(Ct));

    protected async Task<ShipmentChargeDto> ChargesAsync(HttpClient client, Guid shipmentId) =>
        (await client.GetFromJsonAsync<ShipmentChargeDto>($"/api/v1/shipments/{shipmentId}/charges", Ct))!;

    protected static RecordPaymentRequest Payment(decimal amount, string kind = "Payment", string? method = "Upi", string? notes = null, Guid? key = null) =>
        new(kind, method, amount, "REF-" + amount, null, notes, key ?? Guid.NewGuid(), null);
}

/// <summary>Phase 7: pricing, invoices, payments, refunds, voids, COD reconciliation, notifications and billing permissions.</summary>
public sealed class BillingNotificationsApiTests(ApiFixture fixture) : BillingApiTestBase(fixture), IClassFixture<ApiFixture>
{
    [Fact]
    public async Task Bookings_are_priced_from_the_rate_card_and_match_the_quote()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var manager = GgnManager();
        var form = Fixture.ShipmentForm();
        var quote = (await (await PostAsync(manager, "/api/v1/billing/quote", new QuoteRequest(form.OriginCityId, form.DestinationCityId, "Express", "Prepaid", 0m,
            form.Package.ActualWeightKg, form.Package.LengthCm, form.Package.WidthCm, form.Package.HeightCm, form.Package.Count))).Content.ReadFromJsonAsync<QuoteDto>(Ct))!;
        Assert.True(quote.Priced, quote.Message);
        Assert.Equal("National", quote.Zone);
        // 2 pieces of 40×30×20 cm = 9.6 kg volumetric (more than 5 kg actual), billed at 10 kg: 130 + 19 × 65.
        Assert.Equal(10m, quote.ChargeableWeightKg);
        Assert.Equal(1365m, quote.Charges!.Freight);

        var s = await BookAsync(manager);
        var charges = await ChargesAsync(manager, s.Id);
        Assert.True(charges.Priced);
        Assert.Equal(quote.Charges, charges.Charges);
        // The sender is in Haryana, the seller's state: CGST + SGST, no IGST.
        Assert.True(charges.Charges!.Cgst > 0 && charges.Charges.Cgst == charges.Charges.Sgst && charges.Charges.Igst == 0);
        Assert.Equal(charges.Charges.TaxableAmount + charges.Charges.Cgst + charges.Charges.Sgst, charges.Charges.Total);

        // Manual adjustments need reasons and keep the totals consistent.
        using (var noReason = await manager.PutAsJsonAsync($"/api/v1/shipments/{s.Id}/charges", new AdjustChargesRequest(50m, null, 0m, null, charges.RowVersion), Ct))
            Assert.Equal(HttpStatusCode.BadRequest, noReason.StatusCode);
        var adjusted = (await (await manager.PutAsJsonAsync($"/api/v1/shipments/{s.Id}/charges",
            new AdjustChargesRequest(50m, "Packing material", 35.63m, "Loyal sender", charges.RowVersion), Ct)).Content.ReadFromJsonAsync<ShipmentChargeDto>(Ct))!;
        Assert.Equal(charges.Charges.TaxableAmount + 50m - 35.63m, adjusted.Charges!.TaxableAmount);

        // A stale version is a conflict, not a silent overwrite.
        using (var stale = await manager.PutAsJsonAsync($"/api/v1/shipments/{s.Id}/charges", new AdjustChargesRequest(0m, null, 0m, null, charges.RowVersion), Ct))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        // Staff can see charges but not change them.
        using var staff = GgnStaff();
        using (var forbidden = await staff.PutAsJsonAsync($"/api/v1/shipments/{s.Id}/charges", new AdjustChargesRequest(0m, null, 0m, null, null), Ct))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Invoices_take_payments_refunds_and_voids_and_stay_within_their_branch()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var manager = GgnManager();
        using var staff = GgnStaff();
        var first = await BookAsync(manager);
        var second = await BookAsync(manager);

        var uninvoiced = (await staff.GetFromJsonAsync<List<UninvoicedShipmentDto>>("/api/v1/invoices/uninvoiced", Ct))!;
        Assert.Contains(uninvoiced, u => u.ShipmentId == first.Id && u.BillToParty == "Sender" && u.CustomerState == "Haryana");

        using var created = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([first.Id, second.Id], null, "06BBBCC1234D1Z5", "Monthly", null));
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var invoice = (await created.Content.ReadFromJsonAsync<InvoiceDetailsDto>(Ct))!;
        Assert.Matches(@"^INV-\d{4}-\d{6}$", invoice.Number);
        Assert.Equal(("Issued", 2, true, "CourierX Test Logistics"), (invoice.Status, invoice.Items.Count, invoice.IntraState, invoice.Seller.Name));
        Assert.Equal(invoice.Items.Sum(i => i.Total), invoice.Total);
        Assert.Equal(invoice.Total, invoice.Balance);

        // Each shipment can be on only one live invoice; charges and the shipment are locked meanwhile.
        using (var again = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([first.Id], null, null, null, null)))
            Assert.Equal(HttpStatusCode.Conflict, again.StatusCode);
        using (var adjust = await manager.PutAsJsonAsync($"/api/v1/shipments/{first.Id}/charges", new AdjustChargesRequest(1m, "x", 0m, null, null), Ct))
            Assert.Equal(HttpStatusCode.Conflict, adjust.StatusCode);
        using (var cancel = await PostAsync(manager, $"/api/v1/shipments/{first.Id}/cancel", new CancelShipmentRequest("Customer changed their mind")))
            Assert.Contains("Void the invoice", await ProblemDetailAsync(cancel, HttpStatusCode.Conflict));

        // Other branches cannot see it; delivery agents have no billing access at all.
        using (var jpr = JprManager())
        {
            using var foreign = await jpr.GetAsync($"/api/v1/invoices/{invoice.Id}", Ct);
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
            var list = (await jpr.GetFromJsonAsync<PagedResult<InvoiceListItemDto>>("/api/v1/invoices", Ct))!;
            Assert.DoesNotContain(list.Items, i => i.Id == invoice.Id);
        }
        using (var agent = GgnAgent())
        using (var none = await agent.GetAsync("/api/v1/invoices", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);

        // A payment, retried with the same key, is recorded once.
        var key = Guid.NewGuid();
        await OkAsync(PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(100m, key: key)), HttpStatusCode.OK);
        await OkAsync(PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(100m, key: key)), HttpStatusCode.OK);
        var paid = (await staff.GetFromJsonAsync<InvoiceDetailsDto>($"/api/v1/invoices/{invoice.Id}", Ct))!;
        Assert.Equal((100m, "PartiallyPaid", 1), (paid.AmountPaid, paid.Status, paid.Payments.Count));

        // Overpayment, staff refunds and voiding while money is held are refused.
        using (var over = await PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(paid.Balance + 1m)))
            Assert.Equal(HttpStatusCode.Conflict, over.StatusCode);
        using (var staffRefund = await PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(10m, "Refund", "Cash", "Overcharged")))
            Assert.Equal(HttpStatusCode.Forbidden, staffRefund.StatusCode);
        using (var held = await PostAsync(manager, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("Wrong customer", paid.RowVersion)))
            Assert.Contains("Refund", await ProblemDetailAsync(held, HttpStatusCode.Conflict));

        // Refund, then void: the shipments are free to be invoiced again and the history is kept.
        await OkAsync(PostAsync(manager, $"/api/v1/invoices/{invoice.Id}/payments", Payment(100m, "Refund", "Upi", "Billed to the wrong customer")), HttpStatusCode.OK);
        var refunded = (await manager.GetFromJsonAsync<InvoiceDetailsDto>($"/api/v1/invoices/{invoice.Id}", Ct))!;
        Assert.True(refunded.CanVoid);
        await OkAsync(PostAsync(manager, $"/api/v1/invoices/{invoice.Id}/void", new VoidInvoiceRequest("Billed to the wrong customer", refunded.RowVersion)), HttpStatusCode.OK);
        var voided = (await manager.GetFromJsonAsync<InvoiceDetailsDto>($"/api/v1/invoices/{invoice.Id}", Ct))!;
        Assert.Equal(("Void", 2, 0m), (voided.Status, voided.Payments.Count, voided.Balance));
        Assert.Null((await ChargesAsync(manager, first.Id)).InvoiceId);
        using (var reissue = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([first.Id], "Sender", null, null, null)))
            Assert.Equal(HttpStatusCode.Created, reissue.StatusCode);

        // The CSV export carries the invoices for accounts.
        var csv = await staff.GetStringAsync("/api/v1/invoices/export", Ct);
        Assert.Contains(invoice.Number, csv);
    }

    [Fact]
    public async Task Invoices_need_one_customer_and_company_details()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var manager = GgnManager();
        var asha = await BookAsync(manager);
        using var other = await PostAsync(manager, "/api/v1/shipments", Fixture.ShipmentForm(sender: "Ravi Mehta"));
        var ravi = (await other.Content.ReadFromJsonAsync<ShipmentListItemDto>(Ct))!;
        using var mixed = await PostAsync(manager, "/api/v1/invoices", new CreateInvoiceRequest([asha.Id, ravi.Id], null, null, null, null));
        Assert.Contains("same customer", await ProblemDetailAsync(mixed, HttpStatusCode.Conflict));
        using var future = await PostAsync(manager, "/api/v1/invoices", new CreateInvoiceRequest([asha.Id], null, null, null, DateOnly.FromDateTime(DateTime.UtcNow.AddDays(3))));
        Assert.Equal(HttpStatusCode.BadRequest, future.StatusCode);
    }

    [Fact]
    public async Task Cash_collected_at_the_door_is_handed_in_and_paid_out()
    {
        Fixture.SkipIfUnavailable();
        var s = await ReadyForDeliveryAsync("CashOnDelivery", 1250m);
        using (var agent = GgnAgent())
        {
            await Scan(agent, s.Id, "out-for-delivery");
            await Op(agent, s.Id, "pod", new PodRequest("Vikram Rao", null, null, CodCollected: 1250m));
        }
        using var manager = GgnManager();
        var list = (await manager.GetFromJsonAsync<CodListDto>("/api/v1/cod?status=Collected", Ct))!;
        var row = Assert.Single(list.Page.Items, c => c.ShipmentId == s.Id);
        Assert.Equal((1250m, "Collected", "GGN-IT"), (row.Amount, row.Status, row.BranchCode));

        using (var jpr = JprManager())
        using (var foreign = await PostAsync(jpr, "/api/v1/cod/deposit", new CodDepositRequest([row.Id])))
            Assert.Equal(HttpStatusCode.Forbidden, foreign.StatusCode);
        using (var early = await PostAsync(Admin(), "/api/v1/cod/remit", new CodRemitRequest([row.Id], "NEFT-1")))
            Assert.Equal(HttpStatusCode.Conflict, early.StatusCode);
        await OkAsync(PostAsync(manager, "/api/v1/cod/deposit", new CodDepositRequest([row.Id])), HttpStatusCode.OK);
        using (var managerRemit = await PostAsync(manager, "/api/v1/cod/remit", new CodRemitRequest([row.Id], "NEFT-1")))
            Assert.Equal(HttpStatusCode.Forbidden, managerRemit.StatusCode);
        using var admin = Admin();
        await OkAsync(PostAsync(admin, "/api/v1/cod/remit", new CodRemitRequest([row.Id], "NEFT-20261212-77")), HttpStatusCode.OK);
        var done = (await admin.GetFromJsonAsync<CodListDto>($"/api/v1/cod?q={s.TrackingNumber}", Ct))!;
        Assert.Equal(("Remitted", "NEFT-20261212-77"), (done.Page.Items.Single().Status, done.Page.Items.Single().RemittanceReference));
    }

    [Fact]
    public async Task Status_changes_queue_messages_that_the_dispatcher_sends_without_personal_details()
    {
        Fixture.SkipIfUnavailable();
        await SeedTemplatesAsync();
        using var manager = GgnManager();
        var s = await BookAsync(manager);

        // Booked: SMS to sender and receiver, email to the sender (the receiver has no email). Written with the booking.
        var queued = await MessagesAsync(s.Id);
        Assert.Equal(["Email:Sender:+", "Sms:Receiver:+", "Sms:Sender:+"],
            queued.Select(m => $"{m.Channel}:{m.Audience}:{(m.Event == NotificationEvent.ShipmentBooked ? "+" : "-")}").Order().ToArray());
        Assert.Contains(queued, m => m.Recipient == "+919829012345"); // national number completed with Notifications:DefaultCountryCode
        Assert.Contains(queued, m => m.Recipient == "asha@example.com");

        await DispatchAsync();
        var sent = await MessagesAsync(s.Id);
        Assert.All(sent, m => Assert.Equal(NotificationStatus.Sent, m.Status));
        Assert.All(sent, m => Assert.Contains(s.TrackingNumber, m.Body));
        Assert.All(sent, m => Assert.DoesNotContain("MG Road", m.Body));
        Assert.All(sent, m => Assert.DoesNotContain("98100", m.Body));
        Assert.Contains(sent, m => m.Body!.Contains("https://localhost:7281/track/" + s.TrackingNumber, StringComparison.Ordinal));
        var attempts = await WithDbAsync(db => db.NotificationAttempts.CountAsync(a => sent.Select(m => m.Id).Contains(a.MessageId) && a.Succeeded, Ct));
        Assert.Equal(sent.Count, attempts);

        // Booked is sent once per shipment: a reschedule does not repeat it. Pickup queues the sender's email.
        await PickUpAsync(manager, s.Id);
        var afterPickup = await MessagesAsync(s.Id);
        Assert.Equal(3, afterPickup.Count(m => m.Event == NotificationEvent.ShipmentBooked));
        Assert.Single(afterPickup, m => m.Event == NotificationEvent.PickedUp && m.Channel == NotificationChannel.Email);

        // Opting out cancels waiting messages and stops future ones for that address.
        using var admin = Admin();
        await OkAsync(PostAsync(admin, "/api/v1/notifications/opt-outs", new CreateOptOutRequest("Email", "Asha@Example.com", "Asked by phone")), HttpStatusCode.Created);
        Assert.Equal(NotificationStatus.Cancelled, (await MessagesAsync(s.Id)).Single(m => m.Event == NotificationEvent.PickedUp).Status);

        // Staff see the shipment's messages with masked recipients; admins see the outbox.
        var forManager = (await manager.GetFromJsonAsync<List<NotificationMessageDto>>($"/api/v1/shipments/{s.Id}/notifications", Ct))!;
        Assert.All(forManager, m => { Assert.Contains("•", m.Recipient); Assert.Null(m.Body); });
        var outbox = (await admin.GetFromJsonAsync<NotificationMessagesDto>($"/api/v1/notifications/messages?q={s.TrackingNumber}", Ct))!;
        Assert.True(outbox.Counts.Sent >= 3);
        using (var forbidden = await manager.GetAsync("/api/v1/notifications/templates", Ct))
            Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task Templates_are_validated_and_previewed_with_sample_values()
    {
        Fixture.SkipIfUnavailable();
        await SeedTemplatesAsync();
        using var admin = Admin();
        var all = (await admin.GetFromJsonAsync<NotificationTemplatesDto>("/api/v1/notifications/templates", Ct))!;
        Assert.Equal(36, all.Templates.Count);
        Assert.Contains(all.Providers, p => p.Channel == "Sms" && p.Configured && p.DevelopmentOnly);
        var sms = all.Templates.First(t => t.Channel == "Sms" && t.Event == "Delivered" && t.Audience == "Receiver");

        using (var bad = await admin.PutAsJsonAsync($"/api/v1/notifications/templates/{sms.Id}",
            new SaveNotificationTemplateRequest(null, "Delivered to {{ReceiverAddress}}", true, sms.RowVersion), Ct))
            Assert.Equal(HttpStatusCode.BadRequest, bad.StatusCode);
        await OkAsync(admin.PutAsJsonAsync($"/api/v1/notifications/templates/{sms.Id}",
            new SaveNotificationTemplateRequest(null, "{{TrackingNumber}} delivered. Thank you for choosing {{CompanyName}}.", true, sms.RowVersion), Ct));
        using (var stale = await admin.PutAsJsonAsync($"/api/v1/notifications/templates/{sms.Id}",
            new SaveNotificationTemplateRequest(null, "x {{TrackingNumber}}", true, sms.RowVersion), Ct))
            Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);

        var preview = (await (await PostAsync(admin, "/api/v1/notifications/templates/preview",
            new PreviewTemplateRequest("Sms", null, "Hi {{RecipientName}}, {{TrackingNumber}} {{Oops}}"))).Content.ReadFromJsonAsync<PreviewTemplateDto>(Ct))!;
        Assert.Equal("Hi Asha Rao, CRX2026000123", preview.Body);
        Assert.Equal(["Oops"], preview.UnknownPlaceholders);
    }

    [Fact]
    public async Task Billing_configuration_is_for_administrators()
    {
        Fixture.SkipIfUnavailable();
        using var manager = GgnManager();
        using var staff = GgnStaff();
        using (var settings = await manager.GetAsync("/api/v1/billing/settings", Ct)) Assert.Equal(HttpStatusCode.Forbidden, settings.StatusCode);
        using (var card = await PostAsync(manager, "/api/v1/billing/rate-cards", new SaveRateCardRequest("Economy", "Local", 0.5m, 40m, 0.5m, 20m, 40m, true)))
            Assert.Equal(HttpStatusCode.Forbidden, card.StatusCode);
        using (var cards = await staff.GetAsync("/api/v1/billing/rate-cards", Ct)) Assert.Equal(HttpStatusCode.Forbidden, cards.StatusCode);
        using (var cod = await staff.GetAsync("/api/v1/cod", Ct)) Assert.Equal(HttpStatusCode.Forbidden, cod.StatusCode);
        using var admin = Admin();
        using (var invalid = await PostAsync(admin, "/api/v1/billing/rate-cards", new SaveRateCardRequest("Economy", "Local", 0m, 40m, 0.5m, 20m, 40m, true)))
            Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        var kpis = await admin.GetFromJsonAsync<BillingKpisDto>("/api/v1/dashboard/billing?period=last30", Ct);
        Assert.NotNull(kpis);
    }
}

/// <summary>An SMS gateway that is down: every send fails with a temporary error.</summary>
public sealed class FailingSmsProvider : INotificationProvider
{
    public NotificationChannel Channel => NotificationChannel.Sms;
    public string Name => "Failing test gateway";
    public bool IsDevelopmentOnly => false;
    public Task<NotificationSendResult> SendAsync(OutgoingNotification message, CancellationToken ct) =>
        Task.FromResult(NotificationSendResult.Transient("Gateway returned 503."));
}

public sealed class FailingSmsApiFixture : ApiFixture
{
    protected override void ConfigureExtraServices(IServiceCollection services) => services.AddSingleton<INotificationProvider, FailingSmsProvider>();
}

/// <summary>Retries, back-off and the failed queue, with an SMS gateway that keeps failing.</summary>
public sealed class NotificationRetryApiTests(FailingSmsApiFixture fixture) : BillingApiTestBase(fixture), IClassFixture<FailingSmsApiFixture>
{
    [Fact]
    public async Task Failed_sends_back_off_reach_the_failed_queue_and_can_be_retried_while_the_shipment_change_stands()
    {
        Fixture.SkipIfUnavailable();
        await SeedTemplatesAsync();
        using var manager = GgnManager();
        var s = await BookAsync(manager); // the booking succeeds although SMS sending will fail

        var before = DateTime.UtcNow;
        await DispatchAsync();
        var sms = (await MessagesAsync(s.Id)).Where(m => m.Channel == NotificationChannel.Sms).ToList();
        Assert.Equal(2, sms.Count);
        Assert.All(sms, m =>
        {
            Assert.Equal((NotificationStatus.Pending, 1, "Gateway returned 503."), (m.Status, m.Attempts, m.LastError));
            Assert.InRange(m.NextAttemptUtc, before.AddSeconds(50), DateTime.UtcNow.AddMinutes(2)); // first retry after about a minute
        });
        Assert.Equal(NotificationStatus.Sent, (await MessagesAsync(s.Id)).Single(m => m.Channel == NotificationChannel.Email).Status);

        // Make the retries due now and dispatch until the attempts are used up.
        for (var i = 1; i < NotificationMessage.MaxAttempts; i++)
        {
            await WithDbAsync(db => db.NotificationMessages.Where(m => m.ShipmentId == s.Id && m.Status == NotificationStatus.Pending)
                .ExecuteUpdateAsync(u => u.SetProperty(m => m.NextAttemptUtc, DateTime.UtcNow.AddMinutes(-1)), Ct));
            await DispatchAsync();
        }
        sms = (await MessagesAsync(s.Id)).Where(m => m.Channel == NotificationChannel.Sms).ToList();
        Assert.All(sms, m => Assert.Equal((NotificationStatus.Failed, NotificationMessage.MaxAttempts), (m.Status, m.Attempts)));
        Assert.Equal(NotificationMessage.MaxAttempts * 2, await WithDbAsync(db => db.NotificationAttempts.CountAsync(a => sms.Select(m => m.Id).Contains(a.MessageId), Ct)));

        using var admin = Admin();
        var failed = (await admin.GetFromJsonAsync<NotificationMessagesDto>("/api/v1/notifications/messages?status=Failed", Ct))!;
        Assert.True(failed.Page.Items.Count(m => m.ShipmentId == s.Id) == 2 && failed.Page.Items.All(m => m.CanRetry));
        await OkAsync(PostAsync(admin, $"/api/v1/notifications/messages/{sms[0].Id}/retry", new { }));
        var retried = (await MessagesAsync(s.Id)).Single(m => m.Id == sms[0].Id);
        Assert.Equal((NotificationStatus.Pending, 0), (retried.Status, retried.Attempts));

        // The shipment itself is unaffected by any of this.
        Assert.Equal("Booked", (await DetailsAsync(manager, s.Id)).Status);
    }
}
