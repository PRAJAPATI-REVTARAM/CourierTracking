using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Web.Services;

/// <summary>
/// Development-only sample billing: demo settings (labelled as such), rate cards, prices for the demo shipments, COD
/// collections for cash deliveries and a handful of invoices in different states. Runs once, when no rate card exists.
/// The tax rate, GSTIN and company are sample values for local review only; real values are set under Settings, Billing.
/// </summary>
public static class DevelopmentBillingSeed
{
    // Base price for the first 0.5 kg and price per additional 0.5 kg, per service and zone. Same-day has no national card,
    // so the demo also shows unpriced shipments.
    private static readonly (ServiceType Service, PricingZone Zone, decimal Base, decimal Step)[] Cards =
    [
        (ServiceType.Economy, PricingZone.Local, 40m, 20m), (ServiceType.Economy, PricingZone.WithinState, 50m, 25m), (ServiceType.Economy, PricingZone.National, 70m, 35m),
        (ServiceType.Standard, PricingZone.Local, 50m, 25m), (ServiceType.Standard, PricingZone.WithinState, 65m, 30m), (ServiceType.Standard, PricingZone.National, 90m, 45m),
        (ServiceType.Express, PricingZone.Local, 70m, 35m), (ServiceType.Express, PricingZone.WithinState, 90m, 45m), (ServiceType.Express, PricingZone.National, 130m, 65m),
        (ServiceType.SameDay, PricingZone.Local, 150m, 60m), (ServiceType.SameDay, PricingZone.WithinState, 220m, 90m),
    ];

    public static async Task SeedAsync(AppDbContext db, string adminUserId)
    {
        if (await db.RateCards.AnyAsync()) return;
        var settings = await db.BillingSettings.SingleAsync();
        var haryana = await db.States.Where(s => s.Code == "HR").Select(s => (Guid?)s.Id).SingleOrDefaultAsync();
        settings.Update(12.5m, 2m, 40m, "GST", 18m, haryana is not null, "CourierX Logistics (demo data)", haryana is null ? null : "06AABCC1234D1Z5",
            "Sector 44, Gurugram, Haryana 122003", haryana, haryana is null ? null : "Haryana", 15,
            "Demo data for local review only. Not a valid tax invoice.", adminUserId);
        var cards = Cards.Select(c => RateCard.Create(c.Service, c.Zone, 0.5m, c.Base, 0.5m, c.Step, c.Base, true, adminUserId)).ToList();
        db.RateCards.AddRange(cards);

        // Price every demo shipment the same way bookings are priced.
        var shipments = await db.Shipments.Where(s => s.Status != ShipmentStatus.Cancelled).ToListAsync();
        var cityStates = await db.Cities.ToDictionaryAsync(c => c.Id, c => c.StateId);
        Guid? State(Guid? cityId) => cityId is Guid g && cityStates.TryGetValue(g, out var st) ? st : null;
        var charges = new Dictionary<Guid, ShipmentCharge>();
        foreach (var s in shipments.Where(s => s.Package.ChargeableWeightKg > 0))
        {
            var zone = PricingZones.Resolve(s.OriginCityId, s.DestinationCityId, State(s.OriginCityId), State(s.DestinationCityId), s.OriginCity, s.DestinationCity);
            var card = cards.SingleOrDefault(c => c.ServiceType == s.ServiceType && c.Zone == zone);
            if (card is null) continue;
            var charge = ShipmentCharge.Create(s.Id);
            var partyState = s.PaymentMode == PaymentMode.ToPay ? State(s.DestinationCityId) : State(s.OriginCityId);
            charge.Reprice(zone, s.ServiceType, s.Package.ChargeableWeightKg, card, settings, s.PaymentMode, s.CodAmount, settings.IsIntraState(partyState));
            db.ShipmentCharges.Add(charge);
            charges[s.Id] = charge;
        }

        // Cash collected at the door: older collections have already been handed in, the oldest paid out to the sender.
        var now = DateTime.UtcNow;
        var cash = await db.ProofsOfDelivery.Where(p => p.CodCollected > 0).Select(p => new { p.ShipmentId, p.CodCollected, p.ReceivedUtc, p.RecordedByUserId }).ToListAsync();
        // Upgrade script 09 backfills a collection for every cash proof of delivery, so reuse those rather than adding a second one.
        var existing = await db.CodCollections.ToDictionaryAsync(c => c.ShipmentId);
        var serial = 0;
        foreach (var p in cash.OrderBy(p => p.ReceivedUtc))
        {
            if (!existing.TryGetValue(p.ShipmentId, out var c))
            {
                var s = shipments.First(x => x.Id == p.ShipmentId);
                c = CodCollection.Collect(p.ShipmentId, p.CodCollected!.Value, p.ReceivedUtc, p.RecordedByUserId, s.HandlingBranchId);
                db.CodCollections.Add(c);
            }
            if (c.Status == CodStatus.Collected && p.ReceivedUtc < now.AddDays(-3)) c.Deposit(adminUserId);
            if (c.Status == CodStatus.Deposited && p.ReceivedUtc < now.AddDays(-10)) c.Remit($"DEMO-NEFT-{++serial:D4}", adminUserId);
        }
        await db.SaveChangesAsync();

        // A few invoices in different states, for delivered prepaid shipments.
        var today = DateOnly.FromDateTime(now);
        var candidates = shipments.Where(s => s.Status == ShipmentStatus.Delivered && s.PaymentMode == PaymentMode.Prepaid && s.BranchId != null && charges.ContainsKey(s.Id))
            .OrderBy(s => s.BookedUtc).Take(5).ToList();
        var number = 0;
        foreach (var (s, i) in candidates.Select((s, i) => (s, i)))
        {
            var issueDate = today.AddDays(-(24 - i * 5));
            var stateName = await db.Cities.Where(c => c.Id == s.OriginCityId).Select(c => c.State.Name).SingleOrDefaultAsync();
            var party = BillingParty.Create(s.Sender.Name, s.Sender.Company, $"{s.Sender.AddressLine1}, {s.OriginCity}, {s.Sender.PostalCode}", s.Sender.Mobile, s.Sender.Email, null, stateName);
            var invoice = Invoice.Issue($"INV-{issueDate.Year}-{++number:D6}", s.BranchId!.Value, issueDate, BillToParty.Sender, party,
                settings.IsIntraState(State(s.OriginCityId)), settings, [(s, charges[s.Id])], null, adminUserId);
            switch (i)
            {
                case 0: invoice.Record(PaymentKind.Payment, PaymentMethod.BankTransfer, invoice.Total, "DEMO-UTR-1001", issueDate.AddDays(6), null, Guid.NewGuid(), adminUserId); break;
                case 1: invoice.Record(PaymentKind.Payment, PaymentMethod.Upi, Math.Round(invoice.Total / 2, 2), "DEMO-UPI-2207", issueDate.AddDays(3), null, Guid.NewGuid(), adminUserId); break;
                case 4:
                    invoice.Void("Raised against the wrong customer (demo)", adminUserId);
                    charges[s.Id].Unlock();
                    break;
            }
            db.Invoices.Add(invoice);
        }
        if (number > 0) db.DocumentSequences.Add(new DocumentSequence { Key = $"INV-{today.AddDays(-24).Year}", LastValue = number });
        await db.SaveChangesAsync();
    }

    /// <summary>
    /// Development-only: prices the older demo shipments and bills each business account once a month, on the first,
    /// for the previous month's deliveries. Older invoices are paid in full; last month's are part-paid or still open.
    /// Runs once (skipped when an invoice is dated more than 40 days ago, or there are no rate cards yet).
    /// </summary>
    public static async Task SeedHistoryAsync(AppDbContext db, string adminUserId)
    {
        var now = DateTime.UtcNow;
        var today = DateOnly.FromDateTime(now);
        if (!await db.RateCards.AnyAsync() || await db.Invoices.AnyAsync(i => i.IssueDate < today.AddDays(-40))) return;
        var settings = await db.BillingSettings.SingleAsync();
        var cards = await db.RateCards.Where(c => c.IsActive).ToListAsync();
        var cutoff = now.AddDays(-35);
        var shipments = await db.Shipments.Where(s => s.BookedUtc < cutoff && s.Status == ShipmentStatus.Delivered && s.PaymentMode == PaymentMode.Prepaid
            && s.BranchId != null && s.Sender.Company != null && s.DeliveredUtc != null).OrderBy(s => s.DeliveredUtc).ToListAsync();
        if (shipments.Count == 0) return;
        var ids = shipments.Select(s => s.Id).ToList();
        var existing = await db.ShipmentCharges.Where(c => ids.Contains(c.ShipmentId)).ToDictionaryAsync(c => c.ShipmentId);
        var cityStates = await db.Cities.ToDictionaryAsync(c => c.Id, c => c.StateId);
        var stateNames = (await db.Cities.Select(c => new { c.Id, State = c.State.Name }).ToListAsync()).ToDictionary(c => c.Id, c => c.State);
        Guid? State(Guid? cityId) => cityId is Guid g && cityStates.TryGetValue(g, out var st) ? st : null;
        var charges = new Dictionary<Guid, ShipmentCharge>();
        foreach (var s in shipments.Where(s => s.Package.ChargeableWeightKg > 0))
        {
            if (existing.TryGetValue(s.Id, out var known)) { if (!known.Locked) charges[s.Id] = known; continue; }
            var zone = PricingZones.Resolve(s.OriginCityId, s.DestinationCityId, State(s.OriginCityId), State(s.DestinationCityId), s.OriginCity, s.DestinationCity);
            var card = cards.FirstOrDefault(c => c.ServiceType == s.ServiceType && c.Zone == zone);
            if (card is null) continue;
            var charge = ShipmentCharge.Create(s.Id);
            charge.Reprice(zone, s.ServiceType, s.Package.ChargeableWeightKg, card, settings, s.PaymentMode, s.CodAmount, settings.IsIntraState(State(s.OriginCityId)));
            db.ShipmentCharges.Add(charge);
            charges[s.Id] = charge;
        }

        var zoneInfo = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        var groups = shipments.Where(s => charges.ContainsKey(s.Id))
            .GroupBy(s => (Month: DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(s.DeliveredUtc!.Value, zoneInfo)) is var d ? new DateOnly(d.Year, d.Month, 1) : default,
                s.BranchId!.Value, Company: s.Sender.Company!))
            .Where(g => g.Key.Month.AddMonths(1) <= today)
            .OrderBy(g => g.Key.Month).ThenBy(g => g.Key.Company).ToList();
        var sequences = await db.DocumentSequences.Where(x => x.Key.StartsWith("INV-")).ToDictionaryAsync(x => x.Key);
        var lastMonth = new DateOnly(today.Year, today.Month, 1).AddMonths(-1);
        var serial = 0;
        foreach (var g in groups)
        {
            var issueDate = g.Key.Month.AddMonths(1);
            var key = $"INV-{issueDate.Year}";
            if (!sequences.TryGetValue(key, out var seq)) { seq = new DocumentSequence { Key = key, LastValue = 0 }; db.DocumentSequences.Add(seq); sequences[key] = seq; }
            seq.LastValue++;
            var first = g.First();
            var stateName = first.OriginCityId is Guid oc && stateNames.TryGetValue(oc, out var sn) ? sn : null;
            var party = BillingParty.Create($"Accounts, {g.Key.Company}", g.Key.Company, $"{first.Sender.AddressLine1}, {first.OriginCity}, {first.Sender.PostalCode}",
                first.Sender.Mobile, null, null, stateName);
            var invoice = Invoice.Issue($"INV-{issueDate.Year}-{seq.LastValue:D6}", g.Key.Item2, issueDate, BillToParty.Sender, party,
                settings.IsIntraState(State(first.OriginCityId)), settings, g.Select(s => (s, charges[s.Id])).ToList(), "Monthly account billing (demo data)", adminUserId);
            serial++;
            if (g.Key.Month < lastMonth)
            {
                var paidOn = issueDate.AddDays(5 + serial % 12);
                if (paidOn <= today)
                    invoice.Record(PaymentKind.Payment, serial % 3 == 0 ? PaymentMethod.Upi : PaymentMethod.BankTransfer, invoice.Total, $"DEMO-H{serial:D4}", paidOn, null, Guid.NewGuid(), adminUserId);
            }
            else if (serial % 2 == 0 && issueDate.AddDays(4) <= today)
            {
                invoice.Record(PaymentKind.Payment, PaymentMethod.BankTransfer, Math.Round(invoice.Total / 2, 2), $"DEMO-H{serial:D4}", issueDate.AddDays(4), null, Guid.NewGuid(), adminUserId);
            }
            db.Invoices.Add(invoice);
        }
        await db.SaveChangesAsync();
    }
}
