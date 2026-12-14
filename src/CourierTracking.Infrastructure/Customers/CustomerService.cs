using System.Data;
using System.Globalization;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Customers;

/// <summary>
/// Who may see and change customer accounts. Accounts belong to a home branch, or to the whole company when they have none.
/// <list type="bullet">
/// <item>Administrators: everything.</item>
/// <item>Branch managers and staff of an active branch: see their branch's accounts and company-wide accounts, create accounts
/// for their branch, and edit the profile and addresses of their branch's accounts.</item>
/// <item>Branch managers may also put their branch's accounts on hold and release them.</item>
/// <item>Credit limits, payment terms, discounts, contract rates and closing accounts: administrators only.</item>
/// <item>Delivery agents: no access.</item>
/// </list>
/// </summary>
public static class CustomerScope
{
    public static bool CanUseCustomers(this OperatorScope s) => s.IsAdmin || ((s.IsBranchManager || s.IsStaff) && s.BranchActive && s.BranchId.HasValue);

    public static bool CanSee(this OperatorScope s, Guid? homeBranchId) => s.IsAdmin || (s.CanUseCustomers() && (homeBranchId is null || homeBranchId == s.BranchId));

    public static bool CanEditProfile(this OperatorScope s, Guid? homeBranchId) => s.IsAdmin || (s.CanUseCustomers() && homeBranchId is not null && homeBranchId == s.BranchId);

    public static bool CanHold(this OperatorScope s, Guid? homeBranchId) =>
        s.IsAdmin || (s.IsBranchManager && s.BranchActive && homeBranchId is not null && homeBranchId == s.BranchId);

    /// <summary>Accounts the caller may see, for lists and lookups.</summary>
    public static IQueryable<Customer> Visible(this OperatorScope s, IQueryable<Customer> customers)
    {
        if (s.IsAdmin) return customers;
        if (!s.CanUseCustomers()) return customers.Where(_ => false);
        var branchId = s.BranchId;
        return customers.Where(c => c.HomeBranchId == null || c.HomeBranchId == branchId);
    }
}

/// <summary>
/// Creates and changes customer accounts. Every change is written to the account's activity history; credit, pricing and
/// status changes are also in the audit log. Accounts are never deleted: an account with no future is closed.
/// </summary>
public sealed class CustomerService(AppDbContext db)
{
    public async Task<Customer> CreateAsync(CustomerFormRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.CanUseCustomers()) throw new ForbiddenOperationException("You do not have access to customer accounts.");
        var profile = Profile(r);
        var homeBranchId = scope.IsAdmin ? r.HomeBranchId : scope.BranchId;
        if (homeBranchId is { } b && !await db.Branches.AnyAsync(x => x.Id == b && x.IsActive, ct))
            throw new DomainValidationException("Choose an active branch for the account.");
        var address = r.Address is null ? null : await AddressAsync(r.Address, ct);
        await EnsureNoDuplicateAsync(profile, null, ct);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var customer = Customer.Create(await NextCodeAsync(ct), profile, homeBranchId, scope.UserId);
        if (address is not null) customer.AddAddress(address with { IsDefault = true });
        db.Customers.Add(customer);
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.Created,
            $"Account opened ({(profile.Type == CustomerType.Business ? "business" : "individual")})", scope.UserId));
        await SaveAsync("The account could not be saved. Reload and try again.", ct);
        await tx.CommitAsync(ct);
        return customer;
    }

    public async Task UpdateProfileAsync(Guid id, CustomerFormRequest r, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct);
        if (!scope.CanEditProfile(customer.HomeBranchId)) throw new ForbiddenOperationException("You cannot change this customer's details.");
        Expect(customer, r.RowVersion);
        var profile = Profile(r);
        await EnsureNoDuplicateAsync(profile, customer.Id, ct);
        var changes = Changes(customer, profile);
        customer.UpdateProfile(profile);
        if (scope.IsAdmin && r.HomeBranchId != customer.HomeBranchId)
        {
            if (r.HomeBranchId is { } b && !await db.Branches.AnyAsync(x => x.Id == b && x.IsActive, ct))
                throw new DomainValidationException("Choose an active branch for the account.");
            customer.MoveToBranch(r.HomeBranchId);
            changes.Add("managing branch");
        }
        if (changes.Count > 0)
            db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.ProfileUpdated, "Details changed: " + string.Join(", ", changes), scope.UserId));
        await SaveAsync("Someone else changed this customer after you opened it. Reload it and make your change again.", ct);
    }

    public async Task SetTermsAsync(Guid id, CustomerTermsRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.IsAdmin) throw new ForbiddenOperationException("Only administrators can change credit limits, payment terms and discounts.");
        var customer = await LoadAsync(id, scope, ct);
        Expect(customer, r.RowVersion);
        var before = (customer.CreditLimit, customer.PaymentTermsDays, customer.FreightDiscountPercent);
        customer.SetCreditTerms(r.CreditLimit, r.PaymentTermsDays, r.FreightDiscountPercent);
        var parts = new List<string>();
        if (before.CreditLimit != customer.CreditLimit) parts.Add($"credit limit {Rupees(before.CreditLimit)} → {Rupees(customer.CreditLimit)}");
        if (before.PaymentTermsDays != customer.PaymentTermsDays) parts.Add($"payment terms {Terms(before.PaymentTermsDays)} → {Terms(customer.PaymentTermsDays)}");
        if (before.FreightDiscountPercent != customer.FreightDiscountPercent)
            parts.Add($"freight discount {before.FreightDiscountPercent:0.##}% → {customer.FreightDiscountPercent:0.##}%");
        if (parts.Count > 0)
            db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.CreditTermsChanged, Capitalise(string.Join("; ", parts)), scope.UserId));
        await SaveAsync("Someone else changed this customer after you opened it. Reload it and make your change again.", ct);
    }

    public async Task SetStatusAsync(Guid id, CustomerStatusRequest r, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct);
        if (!Enum.TryParse<CustomerStatus>(r.Status, true, out var status) || !Enum.IsDefined(status) || char.IsDigit(r.Status.Trim()[0]))
            throw new DomainValidationException("Choose Active, OnHold or Closed.");
        // Holding and releasing: administrators and the home branch's manager. Closing and reopening a closed account: administrators.
        var closing = status == CustomerStatus.Closed || customer.Status == CustomerStatus.Closed;
        if (closing ? !scope.IsAdmin : !scope.CanHold(customer.HomeBranchId))
            throw new ForbiddenOperationException(closing ? "Only administrators can close or reopen accounts." : "You cannot change this account's status.");
        Expect(customer, r.RowVersion);
        if (customer.Status == status && status == CustomerStatus.Active) return;
        customer.SetStatus(status, r.Reason);
        var summary = status switch
        {
            CustomerStatus.OnHold => "Put on hold: " + customer.StatusReason,
            CustomerStatus.Closed => "Account closed: " + customer.StatusReason,
            _ => "Made active again",
        };
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.StatusChanged, summary, scope.UserId));
        await SaveAsync("Someone else changed this customer after you opened it. Reload it and make your change again.", ct);
    }

    public async Task<Guid> AddAddressAsync(Guid id, CustomerAddressRequest r, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct, includeAddresses: true);
        if (!scope.CanEditProfile(customer.HomeBranchId)) throw new ForbiddenOperationException("You cannot change this customer's addresses.");
        var address = customer.AddAddress(await AddressAsync(r, ct));
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.AddressAdded, $"Address added: {address.Label}, {address.City}", scope.UserId));
        await SaveAsync("Someone else changed this customer at the same time. Reload it and try again.", ct);
        return address.Id;
    }

    public async Task UpdateAddressAsync(Guid id, Guid addressId, CustomerAddressRequest r, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct, includeAddresses: true);
        if (!scope.CanEditProfile(customer.HomeBranchId)) throw new ForbiddenOperationException("You cannot change this customer's addresses.");
        var address = customer.UpdateAddress(addressId, await AddressAsync(r, ct));
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.AddressUpdated, $"Address changed: {address.Label}, {address.City}", scope.UserId));
        await SaveAsync("Someone else changed this customer at the same time. Reload it and try again.", ct);
    }

    public async Task RemoveAddressAsync(Guid id, Guid addressId, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct, includeAddresses: true);
        if (!scope.CanEditProfile(customer.HomeBranchId)) throw new ForbiddenOperationException("You cannot change this customer's addresses.");
        var address = customer.RemoveAddress(addressId);
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.AddressRemoved, $"Address removed: {address.Label}, {address.City}", scope.UserId));
        await SaveAsync("Someone else changed this customer at the same time. Reload it and try again.", ct);
    }

    /// <summary>Adds or changes a contract rate. Existing bookings keep their price until they are repriced.</summary>
    public async Task SetRateAsync(Guid id, CustomerRateRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.IsAdmin) throw new ForbiddenOperationException("Only administrators can set customer rates.");
        var customer = await LoadAsync(id, scope, ct, includeRates: true);
        var service = Parse<ServiceType>(r.ServiceType, "Choose a service type.");
        var zone = Parse<PricingZone>(r.Zone, "Choose a zone.");
        var existed = customer.Rates.Any(x => x.ServiceType == service && x.Zone == zone);
        var rate = customer.SetRate(service, zone, r.BaseWeightKg, r.BasePrice, r.AdditionalWeightStepKg, r.AdditionalStepPrice, r.MinimumCharge, r.IsActive, scope.UserId);
        var label = $"{(service == ServiceType.SameDay ? "Same day" : service.ToString())}, {PricingZones.Describe(zone)}";
        var summary = $"Contract rate {(existed ? "changed" : "added")} for {label}: {Rupees(rate.BasePrice)} up to {rate.BaseWeightKg:0.###} kg, " +
                      $"then {Rupees(rate.AdditionalStepPrice)} per {rate.AdditionalWeightStepKg:0.###} kg, minimum {Rupees(rate.MinimumCharge)}{(rate.IsActive ? "" : " (inactive)")}";
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.PricingChanged, summary, scope.UserId));
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException("The rate was changed by someone else at the same time. Reload and try again."); }
        catch (DbUpdateException ex) when (IsDuplicate(ex)) { throw new BusinessRuleException("A rate for this service and zone was added by someone else at the same time. Reload and try again."); }
    }

    public async Task AddNoteAsync(Guid id, CustomerNoteRequest r, OperatorScope scope, CancellationToken ct)
    {
        var customer = await LoadAsync(id, scope, ct);
        db.CustomerActivities.Add(new CustomerActivity(customer.Id, CustomerActivityKind.Note, r.Text ?? "", scope.UserId));
        await db.SaveChangesAsync(ct);
    }

    // ------------------------------------------------------------ bookings and credit

    /// <summary>
    /// Checks that a customer can take a booking (or an edit) worth <paramref name="newAmount"/>: the account must be active, and an
    /// account on credit must stay within its limit. <paramref name="excludeShipmentId"/> leaves out the shipment being edited.
    /// To-pay bookings are paid by the receiver and are not checked against the sender's credit.
    /// </summary>
    public static async Task EnsureCanBookAsync(AppDbContext db, Customer customer, PaymentMode mode, decimal newAmount, Guid? excludeShipmentId, CancellationToken ct)
    {
        customer.EnsureCanBook();
        if (!customer.OnCredit || mode == PaymentMode.ToPay) return;
        var position = await CustomerQueries.CreditAsync(db, customer.Id, DateOnly.MinValue, excludeShipmentId, ct);
        CustomerCredit.EnsureWithinLimit(customer, new CustomerCredit.Position(customer.CreditLimit, position.Outstanding, position.Uninvoiced), newAmount);
    }

    // ------------------------------------------------------------ helpers

    private async Task<Customer> LoadAsync(Guid id, OperatorScope scope, CancellationToken ct, bool includeAddresses = false, bool includeRates = false)
    {
        IQueryable<Customer> q = db.Customers;
        if (includeAddresses) q = q.Include(c => c.Addresses);
        if (includeRates) q = q.Include(c => c.Rates);
        var customer = await q.SingleOrDefaultAsync(c => c.Id == id, ct) ?? throw new KeyNotFoundException("Customer not found.");
        // Accounts of other branches are reported as not found, as shipments are.
        if (!scope.CanSee(customer.HomeBranchId)) throw new KeyNotFoundException("Customer not found.");
        return customer;
    }

    private static CustomerProfile Profile(CustomerFormRequest r) =>
        CustomerProfile.Create(Parse<CustomerType>(r.Type, "Choose individual or business."), r.Name, r.ContactPerson, r.Mobile, r.Email, r.TaxId, r.Notes);

    /// <summary>Resolves the city from the location masters, so addresses use the same cities as bookings and pricing.</summary>
    private async Task<AddressInput> AddressAsync(CustomerAddressRequest r, CancellationToken ct)
    {
        var city = await db.Cities.AsNoTracking().Where(c => c.Id == r.CityId && c.IsActive)
            .Select(c => new { c.Id, c.Name, State = c.State.Name }).SingleOrDefaultAsync(ct)
            ?? throw new DomainValidationException("Choose an active city.");
        return new AddressInput(r.Label, r.ContactName, r.Mobile, r.AddressLine1, r.AddressLine2, city.Id, city.Name, city.State, r.PostalCode, r.IsDefault);
    }

    /// <summary>
    /// One account per GSTIN, and one open account per mobile number, so bookings and invoices are not split between duplicates.
    /// Numbers are compared on their last ten digits, so "+91 98100 12345" and "9810012345" are the same number.
    /// </summary>
    private async Task EnsureNoDuplicateAsync(CustomerProfile p, Guid? exceptId, CancellationToken ct)
    {
        var last10 = p.Mobile.TrimStart('+')[^10..];
        var clash = await db.Customers.AsNoTracking()
            .Where(c => c.Id != exceptId && ((p.TaxId != null && c.TaxId == p.TaxId) || (c.Mobile.EndsWith(last10) && c.Status != CustomerStatus.Closed)))
            .Select(c => new { c.Code, c.Name, SameTax = p.TaxId != null && c.TaxId == p.TaxId }).FirstOrDefaultAsync(ct);
        if (clash is null) return;
        throw new BusinessRuleException(clash.SameTax
            ? $"GSTIN {p.TaxId} already belongs to {clash.Name} ({clash.Code}). Open that account instead."
            : $"Mobile number {p.Mobile} is already used by {clash.Name} ({clash.Code}). Open that account instead, or close it first.");
    }

    private static List<string> Changes(Customer c, CustomerProfile p)
    {
        var list = new List<string>();
        if (c.Type != p.Type) list.Add("type");
        if (c.Name != p.Name) list.Add("name");
        if (c.ContactPerson != p.ContactPerson) list.Add("contact person");
        if (c.Mobile != p.Mobile) list.Add("mobile");
        if (c.Email != p.Email) list.Add("email");
        if (c.TaxId != p.TaxId) list.Add("GSTIN");
        if (c.Notes != p.Notes) list.Add("notes");
        return list;
    }

    private async Task<string> NextCodeAsync(CancellationToken ct)
    {
        const string key = "CUS";
        var seq = await db.DocumentSequences
            .FromSqlInterpolated($"SELECT [Key], [LastValue] FROM dbo.DocumentSequences WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = {key}")
            .SingleOrDefaultAsync(ct);
        if (seq is null) { seq = new DocumentSequence { Key = key }; db.DocumentSequences.Add(seq); }
        seq.LastValue++;
        return $"{key}-{seq.LastValue:D6}";
    }

    private void Expect(Customer customer, string? rowVersion)
    {
        if (string.IsNullOrWhiteSpace(rowVersion)) return;
        byte[] expected;
        try { expected = Convert.FromBase64String(rowVersion); }
        catch (FormatException) { throw new DomainValidationException("The record version is not valid. Reload and try again."); }
        db.Entry(customer).Property(x => x.RowVersion).OriginalValue = expected;
    }

    private async Task SaveAsync(string conflictMessage, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException(conflictMessage); }
        catch (DbUpdateException ex) when (IsDuplicate(ex)) { throw new BusinessRuleException("Another account with the same GSTIN was saved at the same time. Reload and check."); }
    }

    private static bool IsDuplicate(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };

    private static T Parse<T>(string? value, string message) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && !char.IsDigit(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), true, out var v) && Enum.IsDefined(v)
            ? v : throw new DomainValidationException(message);

    private static string Rupees(decimal amount) => "₹" + amount.ToString("#,##0.00", CultureInfo.GetCultureInfo("en-IN"));
    private static string Terms(int? days) => days is null ? "company standard" : $"{days} days";
    private static string Capitalise(string text) => text.Length == 0 ? text : char.ToUpperInvariant(text[0]) + text[1..];
}
