using System.Net;
using System.Net.Http.Json;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace CourierTracking.IntegrationTests;

/// <summary>
/// Phase 11 customer accounts against SQL Server: who sees and changes which accounts, duplicate checks, holds, customer pricing
/// (discount and contract rates), credit limits at booking, invoicing to the account with its payment terms, and the history.
/// </summary>
public sealed class CustomersApiTests(ApiFixture fixture) : BillingApiTestBase(fixture), IClassFixture<ApiFixture>
{
    private static int mobileSeed = 1000;
    private static string NextMobile() => $"98{Interlocked.Increment(ref mobileSeed):D4}1234";

    private CustomerAddressRequest Address(string line = "Plot 7, Udyog Vihar", bool isDefault = true) =>
        new("Head office", "Rohan Mehta", null, line, "Phase 4", Fixture.OriginCityId, "122015", isDefault);

    private CustomerFormRequest Business(string name, string? mobile = null, string? gstin = null, Guid? home = null) =>
        new("Business", name, "Rohan Mehta", mobile ?? NextMobile(), "accounts@" + name.ToLowerInvariant().Replace(" ", "") + ".example", gstin,
            "Weekly pickups", home, Address());

    private async Task<CustomerDetailsDto> CreateAsync(HttpClient client, CustomerFormRequest form)
    {
        using var response = await client.PostAsJsonAsync("/api/v1/customers", form, Ct);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<CustomerDetailsDto>(Ct))!;
    }

    private async Task<CustomerDetailsDto> GetAsync(HttpClient client, Guid id) =>
        (await client.GetFromJsonAsync<CustomerDetailsDto>($"/api/v1/customers/{id}", Ct))!;

    private async Task<CustomerDetailsDto> PutAsync<T>(HttpClient client, string url, T body, HttpStatusCode expected = HttpStatusCode.OK)
    {
        using var response = await client.PutAsJsonAsync(url, body, Ct);
        Assert.True(response.StatusCode == expected, $"{(int)response.StatusCode}: {await response.Content.ReadAsStringAsync(Ct)}");
        return expected == HttpStatusCode.OK ? (await response.Content.ReadFromJsonAsync<CustomerDetailsDto>(Ct))! : null!;
    }

    private async Task<HttpResponseMessage> BookForAsync(HttpClient client, Guid? customerId, string paymentMode = "Prepaid", string sender = "Rohan Mehta") =>
        await client.PostAsJsonAsync("/api/v1/shipments", Fixture.ShipmentForm(sender: sender, paymentMode: paymentMode) with { CustomerId = customerId }, Ct);

    private async Task<ShipmentListItemDto> BookedForAsync(HttpClient client, Guid? customerId, string paymentMode = "Prepaid")
    {
        using var response = await BookForAsync(client, customerId, paymentMode);
        Assert.True(response.StatusCode == HttpStatusCode.Created, await response.Content.ReadAsStringAsync(Ct));
        return (await response.Content.ReadFromJsonAsync<ShipmentListItemDto>(Ct))!;
    }

    [Fact]
    public async Task Accounts_belong_to_a_branch_and_are_hidden_from_other_branches()
    {
        Fixture.SkipIfUnavailable();
        using var manager = GgnManager();
        using var staff = GgnStaff();
        using var jpr = JprManager();
        using var agent = GgnAgent();

        var mobile = NextMobile();
        // A manager's account always belongs to their branch, whatever branch the form names.
        var created = await CreateAsync(manager, Business("Mehta Exports", mobile, "06AAACM1234K1Z2", home: Fixture.OtherBranchId));
        Assert.Matches(@"^CUS-\d{6}$", created.Code);
        Assert.Equal((Fixture.BranchId, "Active", "Business"), (created.HomeBranchId!.Value, created.Status, created.Type));
        Assert.Equal(mobile, created.Mobile);
        var address = Assert.Single(created.Addresses);
        Assert.Equal(("Gurugram", "Haryana", true), (address.City, address.StateName, address.IsDefault));
        Assert.Equal((true, false, false, true, false), (created.Can.EditProfile, created.Can.EditTerms, created.Can.EditPricing, created.Can.ChangeStatus, created.Can.CloseAccount));

        // Same branch staff see it; another branch's manager does not (not found, not forbidden); delivery agents have no access.
        var list = (await staff.GetFromJsonAsync<PagedResult<CustomerListItemDto>>("/api/v1/customers?q=Mehta", Ct))!;
        Assert.Contains(list.Items, c => c.Id == created.Id && c.City == "Gurugram" && c.HomeBranchName == "Gurugram Test Hub");
        Assert.DoesNotContain((await jpr.GetFromJsonAsync<PagedResult<CustomerListItemDto>>("/api/v1/customers", Ct))!.Items, c => c.Id == created.Id);
        using (var hidden = await jpr.GetAsync($"/api/v1/customers/{created.Id}", Ct)) Assert.Equal(HttpStatusCode.NotFound, hidden.StatusCode);
        using (var none = await agent.GetAsync("/api/v1/customers", Ct)) Assert.Equal(HttpStatusCode.Forbidden, none.StatusCode);
        using (var anonymous = await Fixture.CreatePublicClient().GetAsync("/api/v1/customers", Ct)) Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);

        // One open account per mobile number and one account per GSTIN.
        using (var dupMobile = await manager.PostAsJsonAsync("/api/v1/customers", Business("Mehta Two", "+91 " + mobile), Ct))
            Assert.Contains(created.Code, await ProblemDetailAsync(dupMobile, HttpStatusCode.Conflict));
        using (var dupTax = await jpr.PostAsJsonAsync("/api/v1/customers", Business("Mehta Three", gstin: "06AAACM1234K1Z2"), Ct))
            Assert.Contains("GSTIN", await ProblemDetailAsync(dupTax, HttpStatusCode.Conflict));
        using (var badGstin = await manager.PostAsJsonAsync("/api/v1/customers", Business("Mehta Four", gstin: "NOT-A-GSTIN"), Ct))
            Assert.Equal(HttpStatusCode.BadRequest, badGstin.StatusCode);

        // Staff edit the profile; a stale version is a conflict.
        var edited = await PutAsync(staff, $"/api/v1/customers/{created.Id}",
            Business("Mehta Exports Pvt Ltd", mobile, "06AAACM1234K1Z2") with { RowVersion = created.RowVersion, Address = null });
        Assert.Equal("Mehta Exports Pvt Ltd", edited.Name);
        await PutAsync(staff, $"/api/v1/customers/{created.Id}", Business("Stale", mobile) with { RowVersion = created.RowVersion }, HttpStatusCode.Conflict);

        // Money terms and contract rates are for administrators; closing too. A branch manager may put the account on hold.
        await PutAsync(manager, $"/api/v1/customers/{created.Id}/terms", new CustomerTermsRequest(50_000m, 30, 5m, null), HttpStatusCode.Forbidden);
        await PutAsync(manager, $"/api/v1/customers/{created.Id}/rates", new CustomerRateRequest("Express", "National", 0.5m, 90m, 0.5m, 45m, 90m, true), HttpStatusCode.Forbidden);
        await PutAsync(manager, $"/api/v1/customers/{created.Id}/status", new CustomerStatusRequest("Closed", "Moved away", null), HttpStatusCode.Forbidden);
        await PutAsync(manager, $"/api/v1/customers/{created.Id}/status", new CustomerStatusRequest("OnHold", null, null), HttpStatusCode.BadRequest);
        var held = await PutAsync(manager, $"/api/v1/customers/{created.Id}/status", new CustomerStatusRequest("OnHold", "Cheque bounced", null));
        Assert.Equal(("OnHold", "Cheque bounced", false), (held.Status, held.StatusReason, held.Can.Book));

        // Accounts on hold cannot book.
        using (var blocked = await BookForAsync(staff, created.Id))
            Assert.Contains("on hold", await ProblemDetailAsync(blocked, HttpStatusCode.Conflict), StringComparison.OrdinalIgnoreCase);
        await PutAsync(manager, $"/api/v1/customers/{created.Id}/status", new CustomerStatusRequest("Active", null, null));
        var booked = await BookedForAsync(staff, created.Id);
        Assert.Equal(created.Id, (await DetailsAsync(staff, booked.Id)).Customer?.Id);

        // Another branch cannot book for this account.
        using (var foreign = await jpr.PostAsJsonAsync("/api/v1/shipments", Fixture.ShipmentForm(branchId: Fixture.OtherBranchId) with { CustomerId = created.Id }, Ct))
            Assert.Equal(HttpStatusCode.BadRequest, foreign.StatusCode);

        // Closing frees the mobile number for a new account; closed accounts leave the default list.
        using var admin = Admin();
        await PutAsync(admin, $"/api/v1/customers/{created.Id}/status", new CustomerStatusRequest("Closed", "Merged into group account", null));
        Assert.DoesNotContain((await admin.GetFromJsonAsync<PagedResult<CustomerListItemDto>>("/api/v1/customers", Ct))!.Items, c => c.Id == created.Id);
        Assert.Contains((await admin.GetFromJsonAsync<PagedResult<CustomerListItemDto>>("/api/v1/customers?status=all", Ct))!.Items, c => c.Id == created.Id);
        var successor = await CreateAsync(manager, Business("Mehta Group", mobile));
        Assert.NotEqual(created.Id, successor.Id);
        using (var closedBooking = await BookForAsync(admin, created.Id)) Assert.Equal(HttpStatusCode.Conflict, closedBooking.StatusCode);
    }

    [Fact]
    public async Task Discounts_and_contract_rates_price_the_customers_bookings()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var admin = Admin();
        using var manager = GgnManager();
        // A company-wide account (no home branch): every branch can book for it, only administrators edit it.
        var account = await CreateAsync(admin, Business("Sharma Pharma"));
        Assert.Null(account.HomeBranchId);
        Assert.False((await GetAsync(manager, account.Id)).Can.EditProfile);

        account = await PutAsync(admin, $"/api/v1/customers/{account.Id}/terms", new CustomerTermsRequest(0m, null, 10m, account.RowVersion));
        Assert.Equal(10m, account.Credit.FreightDiscountPercent);
        Assert.Null(account.Credit.Available);

        // Standard card (130 + 19 × 65 = 1365 for 10 kg) less 10%.
        var discounted = await BookedForAsync(manager, account.Id);
        var charges = await ChargesAsync(manager, discounted.Id);
        Assert.Equal(1228.50m, charges.Charges!.Freight);
        Assert.Contains("10% customer discount", charges.PricingBasis);

        // A walk-in booking is unaffected.
        var walkIn = await BookAsync(manager);
        Assert.Equal(1365m, (await ChargesAsync(manager, walkIn.Id)).Charges!.Freight);

        // A contract rate replaces the card and the discount: 100 + 19 × 50 = 1050.
        account = await PutAsync(admin, $"/api/v1/customers/{account.Id}/rates", new CustomerRateRequest("Express", "National", 0.5m, 100m, 0.5m, 50m, 100m, true));
        var rate = Assert.Single(account.Rates);
        Assert.Equal((130m, "National"), (rate.StandardBasePrice, rate.Zone));
        var form = Fixture.ShipmentForm();
        var quote = (await (await PostAsync(manager, "/api/v1/billing/quote", new QuoteRequest(form.OriginCityId, form.DestinationCityId, "Express", "Prepaid", 0m,
            form.Package.ActualWeightKg, form.Package.LengthCm, form.Package.WidthCm, form.Package.HeightCm, form.Package.Count, account.Id))).Content.ReadFromJsonAsync<QuoteDto>(Ct))!;
        Assert.Equal((1050m, "Customer contract rate"), (quote.Charges!.Freight, quote.PricingBasis));
        var contract = await BookedForAsync(manager, account.Id);
        Assert.Equal(quote.Charges, (await ChargesAsync(manager, contract.Id)).Charges);

        // Existing bookings keep their price until repriced; linking a walk-in booking to the account reprices it.
        Assert.Equal(1228.50m, (await ChargesAsync(manager, discounted.Id)).Charges!.Freight);
        var details = await DetailsAsync(manager, walkIn.Id);
        await OkAsync(manager.PutAsJsonAsync($"/api/v1/shipments/{walkIn.Id}", ToForm(details) with { CustomerId = account.Id }, Ct));
        Assert.Equal(1050m, (await ChargesAsync(manager, walkIn.Id)).Charges!.Freight);
        Assert.Equal(account.Id, (await DetailsAsync(manager, walkIn.Id)).Customer?.Id);
        // Guid.Empty removes the link (back to the standard card); leaving it out keeps the link.
        details = await DetailsAsync(manager, walkIn.Id);
        await OkAsync(manager.PutAsJsonAsync($"/api/v1/shipments/{walkIn.Id}", ToForm(details) with { CustomerId = null }, Ct));
        Assert.Equal(account.Id, (await DetailsAsync(manager, walkIn.Id)).Customer?.Id);
        details = await DetailsAsync(manager, walkIn.Id);
        await OkAsync(manager.PutAsJsonAsync($"/api/v1/shipments/{walkIn.Id}", ToForm(details) with { CustomerId = Guid.Empty }, Ct));
        Assert.Null((await DetailsAsync(manager, walkIn.Id)).Customer);
        Assert.Equal(1365m, (await ChargesAsync(manager, walkIn.Id)).Charges!.Freight);

        // The shipment list filters by account.
        var mine = (await manager.GetFromJsonAsync<PagedShipmentsDto>($"/api/v1/shipments?customerId={account.Id}", Ct))!;
        Assert.Equal(new[] { contract.Id, discounted.Id }.Order(), mine.Items.Select(i => i.Id).Order());
    }

    [Fact]
    public async Task Credit_limits_hold_bookings_and_invoices_follow_the_account()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var admin = Admin();
        using var manager = GgnManager();
        using var staff = GgnStaff();
        var account = await CreateAsync(manager, Business("Verma Traders", gstin: "06AAACV5678L1Z9"));
        account = await PutAsync(admin, $"/api/v1/customers/{account.Id}/terms", new CustomerTermsRequest(3000m, 30, 0m, account.RowVersion));
        Assert.Equal((3000m, 3000m), (account.Credit.CreditLimit, account.Credit.Available!.Value));

        // About ₹1,812 a booking: the first fits, the second would exceed ₹3,000.
        var first = await BookedForAsync(staff, account.Id);
        var total = (await ChargesAsync(manager, first.Id)).Charges!.Total;
        account = await GetAsync(manager, account.Id);
        Assert.Equal((0m, total, 3000m - total), (account.Credit.Outstanding, account.Credit.Uninvoiced, account.Credit.Available!.Value));
        using (var over = await BookForAsync(staff, account.Id))
            Assert.Contains("credit limit", await ProblemDetailAsync(over, HttpStatusCode.Conflict), StringComparison.OrdinalIgnoreCase);
        // The receiver pays to-pay bookings, so the sender's limit does not apply.
        var toPay = await BookedForAsync(staff, account.Id, "ToPay");

        // A walk-in booking cannot share an invoice with account bookings.
        var walkIn = await BookAsync(manager);
        using (var mixed = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([first.Id, walkIn.Id], "Sender", null, null, null)))
            Assert.Contains("customer account", await ProblemDetailAsync(mixed, HttpStatusCode.Conflict));

        // The account's bookings are invoiced to the account: its name, GSTIN, default address and 30-day terms (company default is 15).
        var uninvoiced = (await staff.GetFromJsonAsync<List<UninvoicedShipmentDto>>($"/api/v1/invoices/uninvoiced?customerId={account.Id}", Ct))!;
        Assert.Equal(first.Id, Assert.Single(uninvoiced).ShipmentId);
        Assert.Equal(account.Code, uninvoiced[0].Account?.Code);
        using var created = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([first.Id], null, null, null, null));
        Assert.True(created.StatusCode == HttpStatusCode.Created, await created.Content.ReadAsStringAsync(Ct));
        var invoice = (await created.Content.ReadFromJsonAsync<InvoiceDetailsDto>(Ct))!;
        Assert.Equal((account.Id, "Verma Traders", "Rohan Mehta", "06AAACV5678L1Z9"),
            (invoice.Customer!.Id, invoice.BillTo.Company, invoice.BillTo.Name, invoice.BillTo.TaxId));
        Assert.StartsWith("Plot 7, Udyog Vihar", invoice.BillTo.Address);
        Assert.Equal(invoice.IssueDate.AddDays(30), invoice.DueDate);
        var listed = (await staff.GetFromJsonAsync<PagedResult<InvoiceListItemDto>>($"/api/v1/invoices?customerId={account.Id}", Ct))!;
        Assert.Equal(invoice.Id, Assert.Single(listed.Items).Id);

        // Invoiced, the amount moves from uninvoiced to outstanding; paying it frees the credit again.
        account = await GetAsync(manager, account.Id);
        Assert.Equal((invoice.Total, 0m, 1), (account.Credit.Outstanding, account.Credit.Uninvoiced, account.Credit.OpenInvoices));
        using (var stillOver = await BookForAsync(staff, account.Id)) Assert.Equal(HttpStatusCode.Conflict, stillOver.StatusCode);
        await OkAsync(PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(invoice.Total)), HttpStatusCode.OK);
        account = await GetAsync(manager, account.Id);
        Assert.Equal((0m, 0, 3000m), (account.Credit.Outstanding, account.Credit.OpenInvoices, account.Credit.Available!.Value));
        var second = await BookedForAsync(staff, account.Id);

        // The history shows account changes, bookings, the invoice and the payment, newest first.
        await OkAsync(PostAsync(manager, $"/api/v1/customers/{account.Id}/notes", new CustomerNoteRequest("Asked for monthly statements")));
        var activity = (await manager.GetFromJsonAsync<List<CustomerActivityDto>>($"/api/v1/customers/{account.Id}/activity", Ct))!;
        Assert.Equal(activity.OrderByDescending(a => a.OccurredUtc).Select(a => a.Summary), activity.Select(a => a.Summary));
        Assert.Contains(activity, a => a.Kind == "Created");
        Assert.Contains(activity, a => a.Kind == "CreditTermsChanged" && a.Summary.Contains("₹3,000.00") && a.Summary.Contains("30 days"));
        Assert.Contains(activity, a => a.Kind == "Booking" && a.Link == $"/admin/shipment/{second.Id}");
        Assert.Contains(activity, a => a.Kind == "Invoice" && a.Summary.Contains(invoice.Number));
        Assert.Contains(activity, a => a.Kind == "Payment" && a.UserName == "Test Pickup Staff");
        Assert.Contains(activity, a => a.Kind == "Note" && a.UserName == "Test Branch Manager");
        Assert.Contains(activity, a => a.Link == $"/admin/shipment/{toPay.Id}");

        // Credit terms and status changes are in the central audit log.
        var audited = await WithDbAsync(db => db.AuditLogs.AsNoTracking().Where(a => a.EntityType == "Customer" && a.EntityId == account.Id.ToString()).ToListAsync(Ct));
        Assert.Contains(audited, a => a.Summary == "Credit terms changed");
    }

    [Fact]
    public async Task Reports_group_bookings_and_unpaid_invoices_by_account()
    {
        Fixture.SkipIfUnavailable();
        await ConfigureBillingAsync();
        using var admin = Admin();
        using var manager = GgnManager();
        using var staff = GgnStaff();
        var account = await CreateAsync(manager, Business("Kapoor Fabrics"));
        var first = await BookedForAsync(staff, account.Id);
        var second = await BookedForAsync(staff, account.Id);
        await BookedForAsync(staff, null);

        // Bookings report: the account's bookings are one row under its code, whatever sender names they carry.
        var bookings = await RunReportAsync(manager, $"/api/v1/reports/customer-shipments?search={account.Code}");
        var accountColumn = bookings.Columns.FindIndex(c => c.Key == "account");
        var row = Assert.Single(bookings.Rows);
        Assert.Equal(account.Code, row[accountColumn]);
        Assert.Equal("2", row[bookings.Columns.FindIndex(c => c.Key == "shipments")]);

        // Two invoices: one due in 30 days, one made 45 days overdue.
        var invoices = new List<InvoiceDetailsDto>();
        foreach (var id in new[] { first.Id, second.Id })
        {
            using var created = await PostAsync(staff, "/api/v1/invoices", new CreateInvoiceRequest([id], null, null, null, null));
            Assert.Equal(HttpStatusCode.Created, created.StatusCode);
            invoices.Add((await created.Content.ReadFromJsonAsync<InvoiceDetailsDto>(Ct))!);
        }
        var overdueId = invoices[1].Id;
        var today = Fixture.Factory.Services.GetRequiredService<CourierTracking.Application.Features.Operations.OperationsClock>().Today;
        await WithDbAsync(db => db.Invoices.Where(i => i.Id == overdueId)
            .ExecuteUpdateAsync(u => u.SetProperty(i => i.DueDate, today.AddDays(-45)), Ct));

        var aged = await RunReportAsync(manager, $"/api/v1/reports/outstanding?search={account.Code}");
        int Col(string key) => aged.Columns.FindIndex(c => c.Key == key);
        var line = Assert.Single(aged.Rows);
        Assert.Equal(("Kapoor Fabrics", account.Code, "2"), (line[Col("customer")], line[Col("account")], line[Col("invoices")]));
        Assert.Equal(invoices[0].Total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), line[Col("current")]);
        Assert.Equal(invoices[1].Total.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), line[Col("days60")]);
        Assert.Equal((invoices[0].Total + invoices[1].Total).ToString("0.00", System.Globalization.CultureInfo.InvariantCulture), line[Col("total")]);
        Assert.Equal(today.AddDays(-45).ToString("yyyy-MM-dd"), line[Col("oldestDue")]);

        // Another branch's manager never sees this branch's debts; paying in full removes the row.
        Assert.Empty((await RunReportAsync(JprManager(), $"/api/v1/reports/outstanding?search={account.Code}")).Rows);
        foreach (var invoice in invoices)
            await OkAsync(PostAsync(staff, $"/api/v1/invoices/{invoice.Id}/payments", Payment(invoice.Total)), HttpStatusCode.OK);
        Assert.Empty((await RunReportAsync(admin, $"/api/v1/reports/outstanding?search={account.Code}")).Rows);
    }

    private async Task<ReportResultDto> RunReportAsync(HttpClient client, string path)
    {
        using var response = await client.GetAsync(path, Ct);
        Assert.True(response.IsSuccessStatusCode, $"{path}: {(int)response.StatusCode} {await response.Content.ReadAsStringAsync(Ct)}");
        return (await response.Content.ReadFromJsonAsync<ReportResultDto>(Ct))!;
    }

    [Fact]
    public async Task Company_wide_accounts_show_each_branch_its_own_bookings()
    {
        Fixture.SkipIfUnavailable();
        using var admin = Admin();
        using var ggn = GgnManager();
        using var jpr = JprManager();
        var account = await CreateAsync(admin, Business("Nationwide Retail") with { HomeBranchId = null });
        Assert.Null(account.HomeBranchId);
        foreach (var (client, branch) in new[] { (ggn, Fixture.BranchId), (jpr, Fixture.OtherBranchId), (jpr, Fixture.OtherBranchId) })
        {
            using var r = await client.PostAsJsonAsync("/api/v1/shipments", Fixture.ShipmentForm(branchId: branch) with { CustomerId = account.Id }, Ct);
            Assert.True(r.StatusCode == HttpStatusCode.Created, await r.Content.ReadAsStringAsync(Ct));
        }
        async Task<(int List, int Details)> CountsAsync(HttpClient client) =>
            ((await client.GetFromJsonAsync<PagedResult<CustomerListItemDto>>($"/api/v1/customers?q={account.Code}", Ct))!.Items.Single().Shipments,
             (await GetAsync(client, account.Id)).Stats.Shipments);
        Assert.Equal((3, 3), await CountsAsync(admin));
        Assert.Equal((1, 1), await CountsAsync(ggn));
        Assert.Equal((2, 2), await CountsAsync(jpr));
    }

    [Fact]
    public async Task Addresses_are_managed_with_one_default()
    {
        Fixture.SkipIfUnavailable();
        using var staff = GgnStaff();
        var account = await CreateAsync(staff, new CustomerFormRequest("Individual", "Neha Gupta", "ignored for individuals", NextMobile(), null, null, null, null, Address()));
        Assert.Null(account.ContactPerson);
        var first = Assert.Single(account.Addresses);

        using var added = await PostAsync(staff, $"/api/v1/customers/{account.Id}/addresses",
            new CustomerAddressRequest("Warehouse", null, "+91 99999 11111", "Khasra 12, NH-48", null, Fixture.DestinationCityId, "302013", true));
        account = (await added.Content.ReadFromJsonAsync<CustomerDetailsDto>(Ct))!;
        Assert.Equal(2, account.Addresses.Count);
        Assert.Equal(("Warehouse", "Jaipur", "Rajasthan"), (account.Addresses[0].Label, account.Addresses[0].City, account.Addresses[0].StateName));
        Assert.Single(account.Addresses, a => a.IsDefault);

        // The booking form's lookup prefills the sender from the default address.
        var lookup = (await staff.GetFromJsonAsync<List<CustomerLookupDto>>("/api/v1/customers/lookup?q=Neha", Ct))!;
        var match = Assert.Single(lookup, l => l.Id == account.Id);
        Assert.Equal((Fixture.DestinationCityId, "Khasra 12, NH-48", "302013"), (match.DefaultCityId!.Value, match.DefaultSender!.AddressLine1, match.DefaultSender.PostalCode));

        // Removing the default makes the oldest remaining address the default.
        using (var removed = await staff.DeleteAsync($"/api/v1/customers/{account.Id}/addresses/{account.Addresses[0].Id}", Ct))
            account = (await removed.Content.ReadFromJsonAsync<CustomerDetailsDto>(Ct))!;
        Assert.Equal(first.Id, Assert.Single(account.Addresses, a => a.IsDefault).Id);

        using (var badCity = await PostAsync(staff, $"/api/v1/customers/{account.Id}/addresses", Address() with { CityId = Guid.NewGuid() }))
            Assert.Equal(HttpStatusCode.BadRequest, badCity.StatusCode);
        using (var badPostal = await PostAsync(staff, $"/api/v1/customers/{account.Id}/addresses", Address() with { PostalCode = "!" }))
            Assert.Equal(HttpStatusCode.BadRequest, badPostal.StatusCode);
        // Another branch's staff cannot add addresses (the account is not visible to them).
        using var jprStaff = Fixture.CreateStaffClient(Fixture.OtherBranchStaffId, "Staff");
        using (var foreign = await PostAsync(jprStaff, $"/api/v1/customers/{account.Id}/addresses", Address()))
            Assert.Equal(HttpStatusCode.NotFound, foreign.StatusCode);
    }

    private static ShipmentFormRequest ToForm(ShipmentDetailsDto d) => new(
        d.ShipmentType, d.ServiceType, d.TransportMode, d.ReferenceNumber, d.ExpectedDeliveryDate, d.BranchId, d.OriginCityId!.Value, d.DestinationCityId!.Value,
        d.Sender, d.Receiver,
        new PackageDto(d.Package.PackageType, d.Package.Description, d.Package.Count, d.Package.ActualWeightKg, d.Package.LengthCm, d.Package.WidthCm,
            d.Package.HeightCm, d.Package.DeclaredValue, d.Package.IsFragile, d.Package.SpecialInstructions),
        d.PaymentMode, d.CodAmount, d.RowVersion);
}
