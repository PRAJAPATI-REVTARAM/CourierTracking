using CourierTracking.Domain;
using CourierTracking.Infrastructure;
using Microsoft.EntityFrameworkCore;

namespace CourierTracking.Web.Services;

/// <summary>Demo accounts the seed assigns work to.</summary>
public sealed record SeedPeople(string Admin, string GgnManager, string GgnPickup, string GgnAgent, string ChuManager, string ChuAgent, string HubManager);

/// <summary>
/// Development-only demo shipments, so the dashboard, desks, manifests and labels can be reviewed locally.
/// Every shipment goes through the real domain operations (pickup, dispatch, manifests, attempts, holds, returns);
/// only the timestamps are back-dated so the last three weeks have history. Names, numbers and addresses are invented.
/// </summary>
public static class DevelopmentShipmentSeed
{
    private sealed record Place(string City, string StateCode, string Pin);
    private static readonly Place[] Places =
    [
        new("Gurugram", "HR", "122001"), new("Jaipur", "RJ", "302001"), new("Churu", "RJ", "331001"), new("Bikaner", "RJ", "334001"),
        new("Mumbai", "MH", "400001"), new("Pune", "MH", "411001"), new("Bengaluru", "KA", "560001"), new("Ahmedabad", "GJ", "380001"),
        new("Jodhpur", "RJ", "342001"), new("Ludhiana", "PB", "141001"), new("Indore", "MP", "452001"), new("Faridabad", "HR", "121001"),
    ];
    private static readonly string[] First = ["Amit", "Neha", "Ravi", "Pooja", "Karan", "Sonal", "Mohan", "Ritu", "Anil", "Meera", "Vikram", "Isha", "Arjun", "Kavya", "Rohit", "Sneha", "Deepak", "Ananya", "Suresh", "Priya"];
    private static readonly string[] Last = ["Sharma", "Verma", "Kumar", "Singh", "Mehta", "Jain", "Gupta", "Joshi", "Rao", "Iyer", "Patel", "Bansal", "Agarwal", "Chauhan"];
    private static readonly string[] Companies = ["Kapoor Textiles", "Sunrise Pharma", "Desert Crafts", "Metro Electronics", "Blue Lotus Books", "Saffron Foods"];
    private static readonly string[] Contents = ["Documents", "Fabric samples", "Mobile accessories", "Books", "Spare parts", "Handicrafts", "Medicines (non-cold)", "Garments"];

    /// <param name="branches">Gurugram head office, Churu branch, Jaipur hub (in that order).</param>
    public static async Task SeedAsync(AppDbContext db, Branch[] branches, SeedPeople people)
    {
        var cities = await db.Cities.Include(c => c.State).ThenInclude(s => s.Country)
            .Where(c => Places.Select(p => p.City).Contains(c.Name)).ToListAsync();
        var lookup = Places.Select(p => (Place: p, City: cities.FirstOrDefault(c => c.Name == p.City && c.State.Code == p.StateCode)))
            .Where(x => x.City is not null).Select(x => (x.Place, City: x.City!)).ToList();
        if (lookup.Count < 4) return;

        var (ggn, chu, hub) = (branches[0], branches[1], branches[2]);
        var seed = new Seeder(db, new Random(2026));
        await seed.StartAsync();

        // ---------------------------------------------------------------- branch-level flows (booked and delivered by the same branch)
        for (var i = 0; i < 36; i++)
        {
            var atChuru = i % 5 == 4;
            var branch = atChuru ? chu : ggn;
            var (pickupStaff, agent, manager) = atChuru ? ((string?)null, people.ChuAgent, people.ChuManager) : (people.GgnPickup, people.GgnAgent, people.GgnManager);
            var origin = lookup.FirstOrDefault(x => x.Place.City == branch.City);
            if (origin.City is null) origin = lookup[0];
            var destination = lookup[(i * 5 + 1) % lookup.Count];
            if (destination.Place == origin.Place) destination = lookup[(i * 5 + 2) % lookup.Count];

            var service = (ServiceType)(i % 9 == 0 ? 3 : i % 3 == 0 ? 2 : i % 4 == 0 ? 0 : 1);
            var booked = seed.Now.AddHours(-(i < 4 ? seed.Random.Next(1, 8) : seed.Random.Next(10, 21 * 24))).AddMinutes(-seed.Random.Next(0, 59));
            var s = seed.Book(i, origin, destination, service, branch, people.Admin, booked, cod: i % 4 == 1);
            var a = seed.Assign(s, pickupStaff, agent);
            var originText = Seeder.Text(origin.City);
            var destinationText = Seeder.Text(destination.City);
            var serviceDays = Seeder.ServiceDays(service);

            var pickup = booked.AddHours(2 + seed.Random.Next(0, 4));
            var dispatch = pickup.AddHours(3 + seed.Random.Next(0, 5));
            var outForDelivery = dispatch.AddDays(Math.Max(0, serviceDays - 1) + (i % 6 == 2 ? 3 : seed.Random.Next(0, 2))).AddHours(6);
            var delivered = outForDelivery.AddHours(2 + seed.Random.Next(0, 5));
            var actor = new EventActor(manager, branch.Id);
            var staffActor = new EventActor(pickupStaff ?? manager, branch.Id);
            var agentActor = new EventActor(agent, branch.Id);

            if (i % 11 == 7 && pickup < seed.Now)
            {
                seed.At(s, booked.AddHours(1), () => s.Cancel("Sender cancelled before pickup (demo data)", originText, ShipmentLifecycle.CancellableByTransition, actor));
                seed.Set(s, x => x.CancelledUtc, booked.AddHours(1));
                continue;
            }

            if (pickup >= seed.Now)
            {
                // Still waiting for collection: most bookings get a pickup slot.
                if (i % 2 == 0 || i < 3) { seed.At(s, booked.AddMinutes(10), () => s.SchedulePickup(originText, actor)); a.PickupScheduledUtc = pickup; }
                continue;
            }
            a.PickupScheduledUtc = pickup;
            seed.At(s, booked.AddMinutes(10), () => s.SchedulePickup(originText, actor));
            if (i == 9)
            {
                // A failed visit awaiting a new slot.
                seed.At(s, pickup, () => s.RecordPickupFailure(PickupFailureReason.PremisesClosed, originText, "Shop shutter down at 14:00", pickupStaff, staffActor));
                continue;
            }
            seed.At(s, pickup, () => s.ConfirmPickup(originText, "Shipment picked up from sender", pickupStaff, staffActor));
            a.PickedUpUtc = pickup;
            if (i % 2 == 0 && pickup.AddHours(1) < seed.Now) seed.At(s, pickup.AddHours(1), () => s.ReceiveAtOrigin(originText, actor));
            if (dispatch >= seed.Now) continue;
            seed.At(s, dispatch, () => s.Dispatch(originText, "Dispatched for delivery", actor));
            a.DispatchedUtc = dispatch;
            if (outForDelivery >= seed.Now) continue;
            seed.At(s, outForDelivery, () => s.StartDeliveryAttempt(agent, destinationText, "Out for delivery", 3, agentActor));
            a.OutForDeliveryUtc = outForDelivery;
            if (delivered >= seed.Now) continue;

            if (i % 8 == 5)
            {
                seed.At(s, delivered, () => s.RecordDeliveryFailure(DeliveryFailureReason.RecipientUnavailable, destinationText, "Phone switched off", DateOnly.FromDateTime(delivered.AddDays(1)), agentActor));
                if (i % 16 == 5 && delivered.AddDays(1).AddHours(3) < seed.Now)
                {
                    seed.At(s, delivered.AddDays(1), () => s.StartDeliveryAttempt(agent, destinationText, "Out for delivery", 3, agentActor));
                    a.OutForDeliveryUtc = delivered.AddDays(1);
                    seed.Deliver(s, delivered.AddDays(1).AddHours(3), agent, agentActor);
                }
                else if (i == 13 && delivered.AddHours(2) < seed.Now)
                {
                    seed.At(s, delivered.AddHours(2), () => s.PlaceOnHold(ShipmentStatus.AddressIssue, destinationText, "Flat number missing; calling sender for the full address", actor));
                }
                continue;
            }
            seed.Deliver(s, delivered, agent, agentActor);
        }

        // ---------------------------------------------------------------- network flows through the Jaipur hub to Churu
        var gurugram = lookup.First(x => x.Place.City == "Gurugram");
        var churuCity = lookup.FirstOrDefault(x => x.Place.City == "Churu");
        var bikaner = lookup.FirstOrDefault(x => x.Place.City == "Bikaner");
        if (churuCity.City is null || bikaner.City is null) { await seed.FinishAsync(); return; }
        var ggnText = Seeder.Text(gurugram.City);
        var hubText = hub.City;
        var chuText = Seeder.Text(churuCity.City);
        var ggnActor = new EventActor(people.GgnManager, ggn.Id);
        var hubActor = new EventActor(people.HubManager, hub.Id);
        var chuActor = new EventActor(people.ChuManager, chu.Id);
        var chuAgent = new EventActor(people.ChuAgent, chu.Id);

        Shipment PickedUpAtGgn(int n, (Place Place, City City) to, DateTime booked, bool cod = false)
        {
            var s = seed.Book(100 + n, gurugram, to, ServiceType.Standard, ggn, people.Admin, booked, cod);
            var a = seed.Assign(s, people.GgnPickup, null);
            a.PickupScheduledUtc = booked.AddHours(2);
            seed.At(s, booked.AddMinutes(10), () => s.SchedulePickup(ggnText, ggnActor));
            seed.At(s, booked.AddHours(2), () => s.ConfirmPickup(ggnText, "Shipment picked up from sender", people.GgnPickup, new EventActor(people.GgnPickup, ggn.Id)));
            a.PickedUpUtc = booked.AddHours(2);
            seed.At(s, booked.AddHours(3), () => s.ReceiveAtOrigin(ggnText, ggnActor));
            return s;
        }

        // Four days ago: GGN -> hub -> Churu, both manifests closed. Two delivered, one failed three times and now returning.
        var day4 = seed.Now.AddDays(-4).Date.AddHours(4); // 09:30 IST
        var n1 = PickedUpAtGgn(1, churuCity, day4);
        var n2 = PickedUpAtGgn(2, bikaner, day4.AddMinutes(20), cod: true);
        var n3 = PickedUpAtGgn(3, churuCity, day4.AddMinutes(40));
        var m1 = seed.Manifest(ggn, hub, people.GgnManager, day4.AddHours(5), "HR55 AB 1023", "Rakesh Yadav", [n1, n2, n3]);
        seed.Dispatch(m1, day4.AddHours(6), people.GgnManager, ggnText, $"Dispatched to {hub.Name} ({hub.Code}) on manifest {m1.Number}", ggnActor);
        seed.ReceiveManifest(m1, day4.AddHours(11), people.HubManager, hub.Id, isDeliveryBranch: false, hubText, hubActor);
        var m2 = seed.Manifest(hub, chu, people.HubManager, day4.AddHours(14), "RJ14 GD 7781", "Imran Khan", [n1, n2, n3]);
        seed.Dispatch(m2, day4.AddHours(15), people.HubManager, hubText, $"Dispatched to {chu.Name} ({chu.Code}) on manifest {m2.Number}", hubActor);
        seed.ReceiveManifest(m2, day4.AddHours(22), people.ChuManager, chu.Id, isDeliveryBranch: true, chu.City, chuActor);
        foreach (var s in new[] { n1, n2, n3 }) seed.Assign(s, people.GgnPickup, people.ChuAgent).DeliveryAgentId = people.ChuAgent;

        var run1 = day4.AddDays(1).AddHours(1);
        foreach (var s in new[] { n1, n2, n3 }) seed.At(s, run1, () => s.StartDeliveryAttempt(people.ChuAgent, chuText, "Out for delivery", 3, chuAgent));
        seed.Deliver(n1, run1.AddHours(2), people.ChuAgent, chuAgent);
        seed.Deliver(n2, run1.AddHours(3), people.ChuAgent, chuAgent);
        seed.At(n3, run1.AddHours(4), () => n3.RecordDeliveryFailure(DeliveryFailureReason.RecipientUnavailable, chuText, "House locked", null, chuAgent));
        seed.At(n3, run1.AddDays(1), () => n3.StartDeliveryAttempt(people.ChuAgent, chuText, "Out for delivery", 3, chuAgent));
        seed.At(n3, run1.AddDays(1).AddHours(3), () => n3.RecordDeliveryFailure(DeliveryFailureReason.RecipientRefused, chuText, "Recipient says nothing was ordered", null, chuAgent));
        seed.At(n3, run1.AddDays(1).AddHours(6), () => n3.InitiateReturn(ReturnReason.RecipientRefused, chuText, "Refused at the door", chuActor));

        // Today: three shipments on the road to the hub (manifest dispatched, not yet received).
        var today = seed.Now.AddHours(-9);
        var n4 = PickedUpAtGgn(4, churuCity, today);
        var n5 = PickedUpAtGgn(5, bikaner, today.AddMinutes(15), cod: true);
        var n6 = PickedUpAtGgn(6, churuCity, today.AddMinutes(30));
        var m3 = seed.Manifest(ggn, hub, people.GgnManager, today.AddHours(4), "HR55 AB 1023", "Rakesh Yadav", [n4, n5, n6]);
        seed.Dispatch(m3, today.AddHours(5), people.GgnManager, ggnText, $"Dispatched to {hub.Name} ({hub.Code}) on manifest {m3.Number}", ggnActor);

        // Being loaded at Gurugram for a direct run to Churu.
        var n7 = PickedUpAtGgn(7, churuCity, today.AddHours(1));
        var n8 = PickedUpAtGgn(8, churuCity, today.AddHours(1).AddMinutes(30));
        seed.Manifest(ggn, chu, people.GgnManager, today.AddHours(6), null, null, [n7, n8]);

        // Exceptions and returns at Gurugram.
        var n9 = PickedUpAtGgn(9, bikaner, today.AddHours(-20));
        seed.At(n9, today.AddHours(-15), () => n9.PlaceOnHold(ShipmentStatus.Damaged, ggnText, "Outer carton crushed during unloading; contents being checked", ggnActor));
        var n10 = PickedUpAtGgn(10, churuCity, seed.Now.AddDays(-6));
        seed.At(n10, seed.Now.AddDays(-6).AddHours(5), () => n10.InitiateReturn(ReturnReason.SenderRequested, ggnText, "Sender asked to stop the shipment", ggnActor));
        seed.At(n10, seed.Now.AddDays(-5), () => n10.CompleteReturn("Sender (store manager)", ggnText, ggnActor));
        seed.Set(n10, x => x.ReturnedUtc, seed.Now.AddDays(-5));
        seed.Set(n10, x => x.ReturnInitiatedUtc, seed.Now.AddDays(-6).AddHours(5));
        seed.Set(n3, x => x.ReturnInitiatedUtc, run1.AddDays(1).AddHours(6));

        await seed.FinishAsync();
    }

    /// <summary>
    /// Development-only: about ten months of older, completed demo shipments for business accounts, so the dashboard's
    /// twelve-month charts have something to show. Runs once (skipped when anything was booked more than five weeks ago).
    /// Volumes grow towards the present; a few deliveries need a second attempt and some arrive after the promised date.
    /// </summary>
    public static async Task SeedHistoryAsync(AppDbContext db, Branch[] branches, SeedPeople people)
    {
        var now = DateTime.UtcNow;
        if (await db.Shipments.AnyAsync(s => s.BookedUtc < now.AddDays(-35))) return;
        var cities = await db.Cities.Include(c => c.State).ThenInclude(s => s.Country)
            .Where(c => Places.Select(p => p.City).Contains(c.Name)).ToListAsync();
        var lookup = Places.Select(p => (Place: p, City: cities.FirstOrDefault(c => c.Name == p.City && c.State.Code == p.StateCode)))
            .Where(x => x.City is not null).Select(x => (x.Place, City: x.City!)).ToList();
        if (lookup.Count < 4) return;

        var (ggn, chu) = (branches[0], branches[1]);
        var seed = new Seeder(db, new Random(2025));
        await seed.StartAsync();
        const int count = 180;
        // Oldest first, so tracking numbers follow booking order within the year.
        var days = Enumerable.Range(0, count).Select(_ => 36 + Math.Pow(seed.Random.NextDouble(), 1.35) * 300)
            .OrderByDescending(d => d).ToList();
        for (var n = 0; n < count; n++)
        {
            var i = 1000 + n;
            var booked = seed.Now.AddDays(-days[n]).Date.AddHours(4 + seed.Random.Next(0, 9)).AddMinutes(seed.Random.Next(0, 59));
            if (booked.Year != seed.Now.Year) continue;
            var atChuru = n % 4 == 3;
            var branch = atChuru ? chu : ggn;
            var (pickupStaff, agent, manager) = atChuru ? (people.ChuManager, people.ChuAgent, people.ChuManager) : (people.GgnPickup, people.GgnAgent, people.GgnManager);
            var origin = lookup.FirstOrDefault(x => x.Place.City == branch.City);
            if (origin.City is null) origin = lookup[0];
            var destination = lookup[(n * 7 + 3) % lookup.Count];
            if (destination.Place == origin.Place) destination = lookup[(n * 7 + 4) % lookup.Count];
            var service = (ServiceType)(n % 10 == 0 ? 2 : n % 3 == 0 ? 0 : 1);
            var s = seed.Book(i, origin, destination, service, branch, people.Admin, booked, cod: false, accountCompany: Companies[n % Companies.Length]);
            var a = seed.Assign(s, pickupStaff, agent);
            var originText = Seeder.Text(origin.City);
            var destinationText = Seeder.Text(destination.City);
            var actor = new EventActor(manager, branch.Id);
            var agentActor = new EventActor(agent, branch.Id);

            var pickup = booked.AddHours(2 + seed.Random.Next(0, 4));
            var dispatch = pickup.AddHours(3 + seed.Random.Next(0, 5));
            // Roughly one in six arrives a day or two after the promised date.
            var late = n % 6 == 1 ? 1 + n % 2 : 0;
            var outForDelivery = dispatch.AddDays(Math.Max(0, Seeder.ServiceDays(service) - 1) + late + seed.Random.Next(0, 2)).Date.AddHours(4);
            var delivered = outForDelivery.AddHours(2 + seed.Random.Next(0, 5));

            a.PickupScheduledUtc = pickup;
            seed.At(s, booked.AddMinutes(10), () => s.SchedulePickup(originText, actor));
            seed.At(s, pickup, () => s.ConfirmPickup(originText, "Shipment picked up from sender", pickupStaff, new EventActor(pickupStaff, branch.Id)));
            a.PickedUpUtc = pickup;
            seed.At(s, dispatch, () => s.Dispatch(originText, "Dispatched for delivery", actor));
            a.DispatchedUtc = dispatch;
            seed.At(s, outForDelivery, () => s.StartDeliveryAttempt(agent, destinationText, "Out for delivery", 3, agentActor));
            a.OutForDeliveryUtc = outForDelivery;
            if (n % 9 == 4)
            {
                // First visit missed; delivered on the next day's run.
                seed.At(s, delivered, () => s.RecordDeliveryFailure(DeliveryFailureReason.RecipientUnavailable, destinationText, "Recipient not at home",
                    DateOnly.FromDateTime(delivered.AddDays(1)), agentActor));
                outForDelivery = delivered.Date.AddDays(1).AddHours(4);
                delivered = outForDelivery.AddHours(3);
                seed.At(s, outForDelivery, () => s.StartDeliveryAttempt(agent, destinationText, "Out for delivery", 3, agentActor));
                a.OutForDeliveryUtc = outForDelivery;
            }
            seed.Deliver(s, delivered, agent, agentActor);
        }
        await seed.FinishAsync();
    }

    /// <summary>Books and moves demo shipments, then back-dates every new event, attempt and manifest step to its planned time.</summary>
    private sealed class Seeder(AppDbContext db, Random random)
    {
        private readonly HashSet<object> stamped = new(ReferenceEqualityComparer.Instance);
        private readonly HashSet<Guid> completedStamped = [];
        private readonly Dictionary<Guid, ShipmentAssignment> assignments = [];
        private readonly Dictionary<string, long> manifestCounters = [];
        private readonly TimeZoneInfo zone = TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata");
        private TrackingSequence? sequence;
        private long next;

        public DateTime Now { get; } = DateTime.UtcNow;
        public Random Random => random;

        public async Task StartAsync()
        {
            sequence = await db.TrackingSequences.SingleOrDefaultAsync(x => x.Year == Now.Year);
            next = sequence?.LastValue ?? 0;
        }

        public async Task FinishAsync()
        {
            if (sequence is null) db.TrackingSequences.Add(new TrackingSequence { Year = Now.Year, LastValue = next });
            else sequence.LastValue = next;
            foreach (var (key, value) in manifestCounters) db.DocumentSequences.Add(new DocumentSequence { Key = key, LastValue = value });
            await db.SaveChangesAsync();
        }

        public static string Text(City c) => $"{c.Name}, {c.State.Name}, {c.State.Country.Name}";
        public static int ServiceDays(ServiceType service) => service switch { ServiceType.SameDay => 0, ServiceType.Express => 2, ServiceType.Economy => 6, _ => 4 };

        public Shipment Book(int i, (Place Place, City City) origin, (Place Place, City City) destination, ServiceType service, Branch branch, string createdBy, DateTime booked, bool cod,
            string? accountCompany = null)
        {
            var bookedLocal = DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(booked, zone));
            var pieces = 1 + i % 3;
            var weight = Math.Round((decimal)(0.4 + random.NextDouble() * 9), 1);
            var hasDims = i % 2 == 0;
            var input = new ShipmentDetailsInput(
                i % 6 == 0 ? ShipmentType.Document : ShipmentType.Parcel, service, service is ServiceType.Express or ServiceType.SameDay ? TransportMode.Air : TransportMode.Surface,
                i % 3 == 0 ? $"PO-{4100 + i}" : null, bookedLocal.AddDays(ServiceDays(service)),
                Person(origin.Place, accountCompany ?? (i % 5 == 0 ? Companies[i % Companies.Length] : null)),
                Person(destination.Place, null),
                new ShipmentRoute(Text(origin.City), Text(destination.City), origin.City.Id, destination.City.Id),
                PackageDetails.Create(i % 6 == 0 ? PackageType.Envelope : PackageType.Box, Contents[i % Contents.Length], pieces, weight,
                    hasDims ? 30 + i % 4 * 5 : null, hasDims ? 20 + i % 3 * 5 : null, hasDims ? 15 + i % 2 * 10 : null,
                    1000 + i * 250, i % 7 == 3, i % 7 == 3 ? "Handle with care, keep upright" : null, WeightRules.Standard),
                cod ? PaymentMode.CashOnDelivery : accountCompany is null && i % 9 == 4 ? PaymentMode.ToPay : PaymentMode.Prepaid,
                cod ? 499 + i * 75 : 0);
            next++;
            var shipment = Shipment.Book($"CRX{Now.Year}{next:000000}", input, branch.Id, createdBy);
            db.Shipments.Add(shipment);
            Set(shipment, x => x.BookedUtc, booked);
            Stamp(shipment, booked);
            return shipment;
        }

        public ShipmentAssignment Assign(Shipment s, string? pickupStaff, string? agent)
        {
            if (!assignments.TryGetValue(s.Id, out var a))
            {
                a = new ShipmentAssignment { ShipmentId = s.Id, PickupStaffId = pickupStaff, DeliveryAgentId = agent };
                assignments[s.Id] = a;
                db.ShipmentAssignments.Add(a);
            }
            return a;
        }

        /// <summary>Runs one domain operation and dates whatever it recorded.</summary>
        public void At(Shipment s, DateTime at, Action operation)
        {
            operation();
            Stamp(s, at);
        }

        public void Deliver(Shipment s, DateTime at, string agentId, EventActor actor)
        {
            At(s, at, () => s.Deliver(s.Receiver.Name, otpRequired: false, actor));
            Set(s, x => x.DeliveredUtc, at);
            db.ProofsOfDelivery.Add(new ProofOfDelivery
            {
                ShipmentId = s.Id, RecipientName = s.Receiver.Name, Relationship = nameof(RecipientRelationship.Self), DeliveryNotes = "Received in person",
                RecordedByUserId = agentId, ReceivedUtc = at, CodCollected = s.PaymentMode == PaymentMode.CashOnDelivery ? s.CodAmount : null,
            });
        }

        public Domain.DispatchManifest Manifest(Branch from, Branch to, string userId, DateTime at, string? vehicle, string? driver, Shipment[] shipments)
        {
            var key = $"MF-{DateOnly.FromDateTime(TimeZoneInfo.ConvertTimeFromUtc(at, zone)):yyyyMMdd}";
            var n = manifestCounters[key] = manifestCounters.GetValueOrDefault(key) + 1;
            var m = DispatchManifest.Create($"{key}-{n:D3}", from.Id, to.Id, userId, vehicle, driver, null);
            foreach (var s in shipments) m.Load(s.Id);
            db.DispatchManifests.Add(m);
            db.Entry(m).Property(x => x.CreatedUtc).CurrentValue = at;
            foreach (var item in m.Items) db.Entry(item).Property(x => x.LoadedUtc).CurrentValue = at;
            Shipments[m.Id] = shipments;
            return m;
        }

        private Dictionary<Guid, Shipment[]> Shipments { get; } = [];

        public void Dispatch(DispatchManifest m, DateTime at, string userId, string location, string description, EventActor actor)
        {
            m.MarkDispatched(userId);
            db.Entry(m).Property(x => x.DispatchedUtc).CurrentValue = at;
            foreach (var s in Shipments[m.Id]) At(s, at, () => s.Dispatch(location, description, actor));
        }

        public void ReceiveManifest(DispatchManifest m, DateTime at, string userId, Guid branchId, bool isDeliveryBranch, string location, EventActor actor)
        {
            foreach (var s in Shipments[m.Id])
            {
                m.Receive(s.Id, userId);
                At(s, at, () => s.ArriveAt(branchId, isDeliveryBranch, location, actor));
            }
            db.ChangeTracker.DetectChanges();
            foreach (var item in m.Items) db.Entry(item).Property(x => x.ReceivedUtc).CurrentValue = at;
            db.Entry(m).Property(x => x.ClosedUtc).CurrentValue = at;
        }

        /// <summary>Back-dates a timestamp column; the shipment's last-changed time follows the latest one set.</summary>
        public void Set(Shipment s, System.Linq.Expressions.Expression<Func<Shipment, DateTime?>> property, DateTime value)
        {
            var entry = db.Entry(s);
            entry.Property(property).CurrentValue = value;
            entry.Property(x => x.UpdatedUtc).CurrentValue = Max(entry.Property(x => x.UpdatedUtc).CurrentValue, value);
        }

        public void Set(Shipment s, System.Linq.Expressions.Expression<Func<Shipment, DateTime>> property, DateTime value) =>
            db.Entry(s).Property(property).CurrentValue = value;

        private static DateTime? Max(DateTime? a, DateTime? b) => a is null ? b : b is null ? a : a > b ? a : b;

        /// <summary>Dates every event, attempt and attempt outcome not dated yet.</summary>
        private void Stamp(Shipment s, DateTime at)
        {
            db.ChangeTracker.DetectChanges();
            foreach (var e in s.Events.Where(stamped.Add)) db.Entry(e).Property(x => x.OccurredUtc).CurrentValue = at;
            foreach (var p in s.PickupAttempts.Where(stamped.Add)) db.Entry(p).Property(x => x.AttemptedUtc).CurrentValue = at;
            foreach (var d in s.DeliveryAttempts)
            {
                if (stamped.Add(d)) db.Entry(d).Property(x => x.StartedUtc).CurrentValue = at;
                if (d.CompletedUtc is not null && completedStamped.Add(d.Id)) db.Entry(d).Property(x => x.CompletedUtc).CurrentValue = at;
            }
            db.Entry(s).Property(x => x.UpdatedUtc).CurrentValue = at;
        }

        private ContactDetails Person(Place place, string? company)
        {
            var name = $"{First[random.Next(First.Length)]} {Last[random.Next(Last.Length)]}";
            var mobile = $"+91 9{random.Next(10, 99)}{random.Next(10, 99)} {random.Next(10000, 99999)}";
            return ContactDetails.Create(name, company, mobile, null, $"{random.Next(1, 220)}, {(random.Next(2) == 0 ? "MG Road" : "Station Road")}", $"Sector {random.Next(1, 60)}", place.Pin);
        }
    }
}
