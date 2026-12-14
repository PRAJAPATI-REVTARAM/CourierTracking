using System.Data;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Infrastructure.Billing;

/// <summary>
/// Issues invoices, records payments, refunds and adjustments, and voids invoices. Invoices belong to the branch that booked
/// their shipments. Charges are locked while on an invoice; voiding unlocks them so the shipments can be repriced or
/// invoiced again. Money is never deleted: payments are append-only and a void keeps the invoice for audit.
/// </summary>
public sealed class InvoiceService(AppDbContext db, PricingService pricing, OperationsClock clock)
{
    public const int MaxBackdateDays = 31;

    public async Task<Guid> CreateAsync(CreateInvoiceRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.CanBill()) throw new ForbiddenOperationException("You do not have access to billing.");
        var ids = (r.ShipmentIds ?? []).Distinct().ToList();
        if (ids.Count == 0) throw new DomainValidationException("Choose at least one shipment to invoice.");
        if (ids.Count > Invoice.MaxItems) throw new DomainValidationException($"An invoice can include at most {Invoice.MaxItems} shipments.");
        var today = clock.Today;
        var issueDate = r.IssueDate ?? today;
        if (issueDate > today || issueDate < today.AddDays(-MaxBackdateDays))
            throw new DomainValidationException($"The invoice date must be today or within the last {MaxBackdateDays} days.");

        var settings = await db.BillingSettings.AsNoTracking().SingleOrDefaultAsync(ct);
        if (settings is null || string.IsNullOrWhiteSpace(settings.SellerName))
            throw new BusinessRuleException("Set up the company's billing details (Settings, Billing) before issuing invoices.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var shipments = await db.Shipments.Where(s => ids.Contains(s.Id)).ToListAsync(ct);
        if (shipments.Count != ids.Count) throw new KeyNotFoundException("One or more shipments were not found.");
        var branchIds = shipments.Select(s => s.BranchId).Distinct().ToList();
        if (branchIds.Count != 1 || branchIds[0] is not Guid branchId)
            throw new BusinessRuleException("All shipments on an invoice must be booked at the same branch.");
        if (!scope.CanBillBranch(branchId)) throw new ForbiddenOperationException("You can invoice only shipments booked at your branch.");

        var charges = await db.ShipmentCharges.Where(c => ids.Contains(c.ShipmentId)).ToDictionaryAsync(c => c.ShipmentId, ct);
        foreach (var s in shipments)
        {
            if (!charges.TryGetValue(s.Id, out var c)) throw new BusinessRuleException($"{s.TrackingNumber} has no price yet. Add a rate card or reprice it first.");
            if (c.Locked) throw new BusinessRuleException($"{s.TrackingNumber} is already on an invoice.");
        }

        var party = r.BillToParty is { Length: > 0 } p
            ? BillingText.Parse<BillToParty>(p, "Choose to bill the sender or the receiver.")
            : DefaultParty(shipments);
        // Phase 11: when billing the sender, bookings made for a customer account are invoiced to that account (its name, address,
        // GSTIN and payment terms). Account and walk-in bookings, or bookings of two accounts, never share an invoice.
        Customer? customer = null;
        if (party == BillToParty.Sender)
        {
            var accounts = shipments.Select(s => s.CustomerId).Distinct().ToList();
            if (accounts.Count != 1)
                throw new BusinessRuleException(accounts.Contains(null)
                    ? "Some of these shipments were booked for a customer account and some were not. Invoice them separately."
                    : "These shipments belong to different customer accounts. Invoice each account separately.");
            if (accounts[0] is Guid customerId)
                customer = await db.Customers.Include(c => c.Addresses).AsSplitQuery().SingleAsync(c => c.Id == customerId, ct);
        }
        var contacts = shipments.Select(s => party == BillToParty.Receiver ? s.Receiver : s.Sender).ToList();
        if (customer is null && contacts.Select(c => (c.Name.Trim().ToUpperInvariant(), Digits(c.Mobile))).Distinct().Count() != 1)
            throw new BusinessRuleException("All shipments on one invoice must be billed to the same customer (same name and mobile number).");
        var states = await PartyStatesAsync(shipments, party, ct);
        if (states.Select(x => x.StateId).Distinct().Count() != 1)
            throw new BusinessRuleException("All shipments on one invoice must be billed to the same state.");
        var first = shipments.OrderBy(s => s.BookedUtc).First();
        var contact = party == BillToParty.Receiver ? first.Receiver : first.Sender;
        var city = party == BillToParty.Receiver ? first.DestinationCity : first.OriginCity;
        var address = string.Join(", ", new[] { contact.AddressLine1, contact.AddressLine2, city, contact.PostalCode }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var taxId = string.IsNullOrWhiteSpace(r.CustomerTaxId) ? customer?.TaxId : r.CustomerTaxId.Trim().ToUpperInvariant();
        if (taxId is not null && !BillingSettings.IsValidGstin(taxId) && settings.SplitIntraStateTax)
            throw new DomainValidationException("The customer's GSTIN is not valid.");
        BillingParty billTo;
        if (customer is not null)
        {
            // The account's own details; its default address when it has one, otherwise the address on the first booking.
            var business = customer.Type == CustomerType.Business;
            billTo = BillingParty.Create(business ? customer.ContactPerson ?? customer.Name : customer.Name, business ? customer.Name : null,
                customer.DefaultAddress?.OneLine() ?? address, customer.Mobile, customer.Email ?? contact.Email, taxId, states[0].StateName);
        }
        else billTo = BillingParty.Create(contact.Name, contact.Company, address, contact.Mobile, contact.Email, taxId, states[0].StateName);
        var intraState = settings.IsIntraState(states[0].StateId);

        var number = await NextNumberAsync(issueDate.Year, ct);
        var lines = shipments.OrderBy(s => s.BookedUtc).Select(s => (s, charges[s.Id])).ToList();
        var invoice = Invoice.Issue(number, branchId, issueDate, party, billTo, intraState, settings, lines, r.Notes, scope.UserId, customer);
        db.Invoices.Add(invoice);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException("A shipment's charges changed while the invoice was being created. Reload and try again."); }
        catch (DbUpdateException ex) when (IsDuplicate(ex)) { throw new BusinessRuleException("One of these shipments was invoiced by someone else at the same time. Reload and try again."); }
        await tx.CommitAsync(ct);
        return invoice.Id;
    }

    /// <summary>Records a payment, refund or adjustment. A retried request with the same idempotency key is not recorded twice.</summary>
    public async Task RecordAsync(Guid invoiceId, RecordPaymentRequest r, OperatorScope scope, CancellationToken ct)
    {
        var invoice = await LoadAsync(invoiceId, scope, ct);
        var kind = BillingText.Parse<PaymentKind>(r.Kind, "Choose payment, refund or adjustment.");
        if (kind != PaymentKind.Payment && !scope.CanApproveBilling())
            throw new ForbiddenOperationException("Only branch managers and administrators can record refunds and adjustments.");
        PaymentMethod? method = string.IsNullOrWhiteSpace(r.Method) ? null : BillingText.Parse<PaymentMethod>(r.Method, "Choose a valid payment method.");
        if (r.IdempotencyKey == Guid.Empty) throw new DomainValidationException("A request key is required.");
        var existing = await db.InvoicePayments.AsNoTracking().Where(x => x.IdempotencyKey == r.IdempotencyKey).Select(x => (Guid?)x.InvoiceId).SingleOrDefaultAsync(ct);
        if (existing == invoiceId) return; // already recorded by an earlier attempt of this request
        if (existing is not null) throw new BusinessRuleException("This request key was already used for another invoice.");
        var receivedOn = r.ReceivedOn ?? clock.Today;
        if (receivedOn > clock.Today) throw new DomainValidationException("The date cannot be in the future.");
        if (receivedOn < invoice.IssueDate && kind == PaymentKind.Refund) throw new DomainValidationException("A refund cannot be dated before the invoice.");
        if (r.Reference?.Trim().Length > InvoicePayment.MaxReferenceLength) throw new DomainValidationException($"The reference cannot exceed {InvoicePayment.MaxReferenceLength} characters.");
        if (r.Notes?.Trim().Length > 300) throw new DomainValidationException("Notes cannot exceed 300 characters.");
        invoice.Record(kind, method, r.Amount, r.Reference, receivedOn, r.Notes, r.IdempotencyKey, scope.UserId);
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException("The invoice was updated by someone else at the same time. Reload it to see the latest balance."); }
        catch (DbUpdateException ex) when (IsDuplicate(ex))
        {
            // The same request was recorded concurrently. Treat it as done when it was for this invoice.
            db.ChangeTracker.Clear();
            if (await db.InvoicePayments.AnyAsync(x => x.IdempotencyKey == r.IdempotencyKey && x.InvoiceId == invoiceId, ct)) return;
            throw;
        }
    }

    public async Task VoidAsync(Guid invoiceId, VoidInvoiceRequest r, OperatorScope scope, CancellationToken ct)
    {
        if (!scope.CanApproveBilling()) throw new ForbiddenOperationException("Only branch managers and administrators can void invoices.");
        var invoice = await LoadAsync(invoiceId, scope, ct, includeItems: true);
        BillingText.ExpectVersion(db, invoice, r.RowVersion);
        invoice.Void(r.Reason, scope.UserId);
        foreach (var charge in await db.ShipmentCharges.Where(c => c.InvoiceId == invoiceId).ToListAsync(ct)) charge.Unlock();
        await BillingText.SaveAsync(db, "The invoice changed while you were voiding it. Reload it and try again.", ct);
    }

    /// <summary>Recalculates a shipment's charges from the current rate card and settings, keeping manual adjustments.</summary>
    public async Task RepriceAsync(Guid shipmentId, OperatorScope scope, CancellationToken ct)
    {
        var s = await LoadShipmentForBillingAsync(shipmentId, scope, approve: true, ct);
        if (s.Status == ShipmentStatus.Cancelled) throw new BusinessRuleException("Cancelled shipments are not repriced.");
        if (await pricing.ApplyAsync(s, ct) is null)
            throw new BusinessRuleException("No active rate card covers this shipment's service and zone, or its weight is not recorded.");
        await BillingText.SaveAsync(db, "The charges changed while you were repricing them. Reload and try again.", ct);
    }

    /// <summary>Manual additional charges and discount, each with a reason (branch managers and administrators).</summary>
    public async Task AdjustAsync(Guid shipmentId, AdjustChargesRequest r, OperatorScope scope, CancellationToken ct)
    {
        var s = await LoadShipmentForBillingAsync(shipmentId, scope, approve: true, ct);
        var charge = await db.ShipmentCharges.SingleOrDefaultAsync(c => c.ShipmentId == shipmentId, ct)
                     ?? throw new BusinessRuleException("This shipment has no price yet. Add a rate card or reprice it first.");
        BillingText.ExpectVersion(db, charge, r.RowVersion);
        var settings = await pricing.SettingsAsync(ct);
        var party = s.PaymentMode == PaymentMode.ToPay ? BillToParty.Receiver : BillToParty.Sender;
        charge.Adjust(r.AdditionalCharges, r.AdditionalChargesNote, r.Discount, r.DiscountReason, await pricing.IsIntraStateAsync(s, party, settings, ct), scope.UserId);
        await BillingText.SaveAsync(db, "The charges were changed by someone else. Reload them and try again.", ct);
    }

    internal async Task<Shipment> LoadShipmentForBillingAsync(Guid shipmentId, OperatorScope scope, bool approve, CancellationToken ct)
    {
        var s = await db.Shipments.SingleOrDefaultAsync(x => x.Id == shipmentId, ct) ?? throw new KeyNotFoundException("Shipment not found.");
        if (!scope.CanBillBranch(s.BranchId)) throw new KeyNotFoundException("Shipment not found.");
        if (approve && !scope.CanApproveBilling()) throw new ForbiddenOperationException("Only branch managers and administrators can change charges.");
        return s;
    }

    private async Task<Invoice> LoadAsync(Guid id, OperatorScope scope, CancellationToken ct, bool includeItems = false)
    {
        var query = includeItems ? db.Invoices.Include(i => i.Items) : db.Invoices.AsQueryable();
        var invoice = await query.SingleOrDefaultAsync(i => i.Id == id, ct) ?? throw new KeyNotFoundException("Invoice not found.");
        // Other branches' invoices are reported as not found rather than forbidden, so their existence is not revealed.
        if (!scope.CanBillBranch(invoice.BranchId)) throw new KeyNotFoundException("Invoice not found.");
        return invoice;
    }

    private static BillToParty DefaultParty(List<Shipment> shipments)
    {
        var parties = shipments.Select(s => s.PaymentMode == PaymentMode.ToPay ? BillToParty.Receiver : BillToParty.Sender).Distinct().ToList();
        return parties.Count == 1 ? parties[0] : throw new DomainValidationException("These shipments are paid by different parties. Choose who to bill.");
    }

    private async Task<List<(Guid? StateId, string? StateName)>> PartyStatesAsync(List<Shipment> shipments, BillToParty party, CancellationToken ct)
    {
        var cityIds = shipments.Select(s => party == BillToParty.Receiver ? s.DestinationCityId : s.OriginCityId).ToList();
        var known = cityIds.Where(x => x.HasValue).Select(x => x!.Value).Distinct().ToList();
        var states = await db.Cities.AsNoTracking().Where(c => known.Contains(c.Id))
            .Select(c => new { c.Id, c.StateId, c.State.Name }).ToDictionaryAsync(c => c.Id, ct);
        return cityIds.Select(id => id is Guid g && states.TryGetValue(g, out var st) ? ((Guid?)st.StateId, (string?)st.Name) : (null, null)).ToList();
    }

    private async Task<string> NextNumberAsync(int year, CancellationToken ct)
    {
        var key = $"INV-{year}";
        var seq = await db.DocumentSequences
            .FromSqlInterpolated($"SELECT [Key], [LastValue] FROM dbo.DocumentSequences WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = {key}")
            .SingleOrDefaultAsync(ct);
        if (seq is null) { seq = new DocumentSequence { Key = key }; db.DocumentSequences.Add(seq); }
        seq.LastValue++;
        return $"{key}-{seq.LastValue:D6}";
    }

    private static string Digits(string? value) => new((value ?? "").Where(char.IsDigit).ToArray());

    internal static bool IsDuplicate(DbUpdateException ex) => ex.InnerException is SqlException { Number: 2601 or 2627 };
}
