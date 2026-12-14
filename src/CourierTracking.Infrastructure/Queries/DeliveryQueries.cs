using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Delivery;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Queries;

/// <summary>Read models for pickup and delivery desks, run sheets, dispatch manifests and the operational side of a shipment.</summary>
public sealed class DeliveryQueries(AppDbContext db, OperationsClock clock, IOptions<DeliveryOptions> deliveryOptions)
{
    public const int MaxQueueItems = 200;
    private DeliveryOptions Options => deliveryOptions.Value;

    private static readonly ShipmentStatus[] PickupStatuses = [ShipmentStatus.Booked, ShipmentStatus.PickupScheduled, ShipmentStatus.PickupFailed];
    private static readonly ShipmentStatus[] ReadyStatuses = [ShipmentStatus.InTransit, ShipmentStatus.ArrivedAtDestination];

    // ------------------------------------------------------------------ queues

    public static bool IsQueue(string? queue) => queue is not null && OperationQueues.All.Contains(queue);

    /// <summary>
    /// One operations queue for the caller's scope. Pickups follow the booking branch; every other queue follows custody
    /// (the branch currently holding the shipment). Shipments loaded on a manifest are excluded from the ready queue.
    /// </summary>
    public async Task<OperationsQueueDto> QueueAsync(OperatorScope scope, string queue, string? search, Guid? branchId, CancellationToken ct)
    {
        var visible = scope.Visible(db.Shipments.AsNoTracking(), db);
        // Desks work on what their branch holds (custody); before pickup that is the booking branch.
        if (scope.IsAdmin && branchId is { } b) visible = visible.Where(x => x.HandlingBranchId == b);
        else if (!scope.IsAdmin && scope.BranchId is { } own) visible = visible.Where(x => x.HandlingBranchId == own);

        var loaded = db.DispatchManifestItems.Where(i => i.Status == ManifestItemStatus.Loaded);
        var counts = await visible.GroupBy(x => x.Status).Select(g => new { g.Key, Count = g.Count() }).ToListAsync(ct);
        int Count(IEnumerable<ShipmentStatus> statuses) => counts.Where(c => statuses.Contains(c.Key)).Sum(c => c.Count);
        var readyCount = await visible.CountAsync(x => ReadyStatuses.Contains(x.Status) && !loaded.Any(i => i.ShipmentId == x.Id), ct);
        var tabCounts = new Dictionary<string, int>
        {
            [OperationQueues.Pickups] = Count(PickupStatuses),
            [OperationQueues.Ready] = readyCount,
            [OperationQueues.Out] = Count([ShipmentStatus.OutForDelivery]),
            [OperationQueues.Failed] = Count([ShipmentStatus.DeliveryFailed]),
            [OperationQueues.Exceptions] = Count(ShipmentLifecycle.HoldStatuses),
            [OperationQueues.Returns] = Count([ShipmentStatus.ReturnInitiated]),
        };

        var q = queue switch
        {
            OperationQueues.Pickups => visible.Where(x => PickupStatuses.Contains(x.Status)),
            OperationQueues.Ready => visible.Where(x => ReadyStatuses.Contains(x.Status) && !loaded.Any(i => i.ShipmentId == x.Id)),
            OperationQueues.Out => visible.Where(x => x.Status == ShipmentStatus.OutForDelivery),
            OperationQueues.Failed => visible.Where(x => x.Status == ShipmentStatus.DeliveryFailed),
            OperationQueues.Exceptions => visible.Where(x => ShipmentLifecycle.HoldStatuses.Contains(x.Status)),
            OperationQueues.Returns => visible.Where(x => x.Status == ShipmentStatus.ReturnInitiated),
            _ => throw new ArgumentOutOfRangeException(nameof(queue)),
        };
        if (!string.IsNullOrWhiteSpace(search))
        {
            var term = search.Trim();
            var number = TrackingNumber.TryNormalize(term, out var normalized) ? normalized : null;
            q = q.Where(x => x.TrackingNumber == number || x.TrackingNumber.Contains(term) || x.Receiver.Name.Contains(term) || x.Sender.Name.Contains(term) ||
                             x.Receiver.PostalCode.Contains(term) || x.Sender.PostalCode.Contains(term) || x.DestinationCity.Contains(term) || x.OriginCity.Contains(term));
        }
        var total = await q.CountAsync(ct);

        // Pickups: soonest scheduled first; deliveries: most urgent (expected date) first, then by postal code to group areas.
        q = queue == OperationQueues.Pickups
            ? q.OrderBy(x => db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupScheduledUtc).FirstOrDefault() == null)
               .ThenBy(x => db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupScheduledUtc).FirstOrDefault())
               .ThenBy(x => x.BookedUtc)
            : q.OrderBy(x => x.ExpectedDeliveryDate == null).ThenBy(x => x.ExpectedDeliveryDate).ThenBy(x => x.Receiver.PostalCode).ThenBy(x => x.TrackingNumber);

        var today = clock.Today;
        var rows = await q.Take(MaxQueueItems).Select(x => new
        {
            x.Id, x.TrackingNumber, x.Status, x.HeldFromStatus, x.ServiceType, SenderName = x.Sender.Name, ReceiverName = x.Receiver.Name,
            ReceiverMobile = x.Receiver.Mobile, x.Receiver.AddressLine1, x.Receiver.AddressLine2, ReceiverPostal = x.Receiver.PostalCode,
            x.OriginCity, x.DestinationCity, Pieces = x.Package.Count, x.PaymentMode, x.CodAmount, x.ExpectedDeliveryDate,
            BranchCode = db.Branches.Where(b => b.Id == x.BranchId).Select(b => b.Code).FirstOrDefault(),
            HandlingCode = db.Branches.Where(b => b.Id == x.HandlingBranchId).Select(b => b.Code).FirstOrDefault(),
            // Scalar lookups, one per column: each is an index seek per returned row. Projecting an anonymous object with
            // FirstOrDefault() made EF number every row of ShipmentAssignments and DeliveryAttempts (ROW_NUMBER over the
            // whole table) and join the result, which took over a second at 200,000 shipments.
            PickupStaffId = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupStaffId).FirstOrDefault(),
            PickupName = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupStaff!.DisplayName).FirstOrDefault(),
            PickupScheduledUtc = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.PickupScheduledUtc).FirstOrDefault(),
            DeliveryAgentId = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.DeliveryAgentId).FirstOrDefault(),
            AgentName = db.ShipmentAssignments.Where(a => a.ShipmentId == x.Id).Select(a => a.DeliveryAgent!.DisplayName).FirstOrDefault(),
            Attempts = x.DeliveryAttempts.Count(),
            LastFailureReason = x.DeliveryAttempts.Where(a => a.Outcome == AttemptOutcome.Failed).OrderByDescending(a => a.Number)
                .Select(a => a.FailureReason).FirstOrDefault(),
            LastFailureNextAttempt = x.DeliveryAttempts.Where(a => a.Outcome == AttemptOutcome.Failed).OrderByDescending(a => a.Number)
                .Select(a => a.NextAttemptDate).FirstOrDefault(),
            PickupFailures = x.PickupAttempts.Count(p => p.Outcome == PickupOutcome.Failed),
            Manifest = loaded.Where(i => i.ShipmentId == x.Id).Join(db.DispatchManifests, i => i.ManifestId, m => m.Id, (i, m) => m.Number).FirstOrDefault(),
            Updated = x.UpdatedUtc ?? x.BookedUtc,
        }).ToListAsync(ct);

        var items = rows.Select(r => new QueueItemDto(
            r.Id, r.TrackingNumber, r.Status.ToString(), r.HeldFromStatus?.ToString(), r.ServiceType.ToString(), r.SenderName, r.ReceiverName,
            r.ReceiverMobile, string.Join(", ", new[] { r.AddressLine1, r.AddressLine2 }.Where(s => !string.IsNullOrWhiteSpace(s))), r.ReceiverPostal,
            r.OriginCity, r.DestinationCity, r.Pieces, r.PaymentMode.ToString(), r.CodAmount, r.ExpectedDeliveryDate,
            ShipmentPolicyDelayed(r.Status, r.ExpectedDeliveryDate, today), r.BranchCode, r.HandlingCode,
            r.PickupStaffId, r.PickupName, Utc(r.PickupScheduledUtc),
            r.DeliveryAgentId, r.AgentName, r.Attempts,
            r.LastFailureReason is { } reason ? OperationReasons.Text(reason) : null, r.LastFailureNextAttempt,
            r.PickupFailures, r.Manifest, Utc(r.Updated)!.Value)).ToList();
        return new OperationsQueueDto(queue, tabCounts, items, total, Options.MaxDeliveryAttempts);
    }

    // ------------------------------------------------------------------ run sheet

    /// <summary>Printable run sheet: the agent's delivery attempts started on <paramref name="date"/> (business-local day).</summary>
    public async Task<RunSheetDto?> RunSheetAsync(string agentId, DateOnly date, CancellationToken ct)
    {
        var agent = await db.Users.AsNoTracking().Where(u => u.Id == agentId)
            .Select(u => new { u.DisplayName, Code = u.Branch != null ? u.Branch.Code : null, Name = u.Branch != null ? u.Branch.Name : null }).SingleOrDefaultAsync(ct);
        if (agent is null) return null;
        var (start, end) = (clock.StartOfDayUtc(date), clock.StartOfDayUtc(date.AddDays(1)));
        var rows = await db.DeliveryAttempts.AsNoTracking().Where(a => a.AgentUserId == agentId && a.StartedUtc >= start && a.StartedUtc < end)
            .Join(db.Shipments, a => a.ShipmentId, s => s.Id, (a, s) => new { a, s })
            .OrderBy(x => x.a.StartedUtc).ThenBy(x => x.s.Receiver.PostalCode)
            .Select(x => new
            {
                x.s.Id, x.s.TrackingNumber, x.s.Receiver, x.s.DestinationCity, Pieces = x.s.Package.Count, x.s.Package.ChargeableWeightKg,
                x.s.Package.IsFragile, x.s.Package.SpecialInstructions, x.s.PaymentMode, x.s.CodAmount,
                x.a.Number, x.a.StartedUtc, x.a.Outcome, OtpIssued = x.a.OtpHash != null,
            }).ToListAsync(ct);

        var stops = rows.Select((r, i) => new RunSheetStopDto(i + 1, r.Id, r.TrackingNumber, r.Receiver.Name, r.Receiver.Company,
            string.Join(", ", new[] { r.Receiver.AddressLine1, r.Receiver.AddressLine2 }.Where(s => !string.IsNullOrWhiteSpace(s))),
            r.DestinationCity, r.Receiver.PostalCode, r.Receiver.Mobile, r.Pieces, r.ChargeableWeightKg, r.PaymentMode.ToString(),
            r.PaymentMode == PaymentMode.CashOnDelivery ? r.CodAmount : 0m, r.Number, Utc(r.StartedUtc)!.Value, r.Outcome.ToString(), r.OtpIssued,
            r.IsFragile, r.SpecialInstructions)).ToList();
        return new RunSheetDto(agent.DisplayName, agent.Code, agent.Name, date, clock.UtcNow, clock.ZoneLabel, stops,
            stops.Where(s => s.Outcome != nameof(AttemptOutcome.Failed)).Sum(s => s.CodAmount),
            stops.Count(s => s.Outcome == nameof(AttemptOutcome.Delivered)), stops.Count(s => s.Outcome == nameof(AttemptOutcome.Failed)),
            stops.Count(s => s.Outcome == nameof(AttemptOutcome.Pending)));
    }

    // ------------------------------------------------------------------ manifests

    /// <param name="direction">outbound (from the caller's branch), inbound (to it) or null for both.</param>
    public async Task<List<ManifestSummaryDto>> ManifestsAsync(OperatorScope scope, string? direction, ManifestStatus? status, CancellationToken ct)
    {
        var q = db.DispatchManifests.AsNoTracking();
        if (!scope.IsAdmin)
        {
            if (scope.BranchId is not Guid own || !scope.BranchActive) return [];
            q = direction switch
            {
                "outbound" => q.Where(m => m.OriginBranchId == own),
                "inbound" => q.Where(m => m.DestinationBranchId == own),
                _ => q.Where(m => m.OriginBranchId == own || m.DestinationBranchId == own),
            };
        }
        if (status is { } st) q = q.Where(m => m.Status == st);
        // Active manifests first, then the most recent.
        q = q.OrderBy(m => m.Status == ManifestStatus.Closed || m.Status == ManifestStatus.Cancelled).ThenByDescending(m => m.CreatedUtc);
        return await Summaries(q.Take(200)).ToListAsync(ct);
    }

    public async Task<ManifestDetailsDto?> ManifestAsync(Guid id, OperatorScope scope, CancellationToken ct)
    {
        var summary = await Summaries(db.DispatchManifests.AsNoTracking().Where(m => m.Id == id)).SingleOrDefaultAsync(ct);
        if (summary is null) return null;
        var extra = await db.DispatchManifests.AsNoTracking().Where(m => m.Id == id).Select(m => new
        {
            m.Notes,
            DispatchedBy = db.Users.Where(u => u.Id == m.DispatchedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
            ClosedBy = db.Users.Where(u => u.Id == m.ClosedByUserId).Select(u => u.DisplayName).FirstOrDefault(),
        }).SingleAsync(ct);
        var items = await Items(db.DispatchManifestItems.AsNoTracking().Where(i => i.ManifestId == id)).ToListAsync(ct);
        return new ManifestDetailsDto(summary, extra.Notes, items,
            CanLoad: summary.Status == nameof(ManifestStatus.Open) && scope.CanRunBranch(summary.OriginBranchId),
            CanReceive: summary.Status == nameof(ManifestStatus.Dispatched) && scope.CanRunBranch(summary.DestinationBranchId),
            extra.DispatchedBy, extra.ClosedBy);
    }

    public Task<ManifestItemDto?> ManifestItemAsync(Guid manifestId, Guid shipmentId, CancellationToken ct) =>
        Items(db.DispatchManifestItems.AsNoTracking().Where(i => i.ManifestId == manifestId && i.ShipmentId == shipmentId)).FirstOrDefaultAsync(ct)!;

    /// <summary>Shipments at the manifest's origin that could be loaded (not on another active manifest).</summary>
    public async Task<List<ManifestCandidateDto>> CandidatesAsync(Guid manifestId, CancellationToken ct)
    {
        var origin = await db.DispatchManifests.Where(m => m.Id == manifestId).Select(m => (Guid?)m.OriginBranchId).SingleOrDefaultAsync(ct);
        if (origin is null) return [];
        return await db.Shipments.AsNoTracking()
            .Where(s => s.HandlingBranchId == origin && ManifestService.LoadableStatuses.Contains(s.Status))
            .Where(s => !(s.Status == ShipmentStatus.ReturnInitiated && s.HandlingBranchId == s.BranchId))
            .Where(s => !db.DispatchManifestItems.Any(i => i.ShipmentId == s.Id && i.Status == ManifestItemStatus.Loaded))
            .OrderBy(s => s.DestinationCity).ThenBy(s => s.TrackingNumber).Take(MaxQueueItems)
            .Select(s => new ManifestCandidateDto(s.Id, s.TrackingNumber, s.Status.ToString(), s.Status == ShipmentStatus.ReturnInitiated ? s.OriginCity : s.DestinationCity,
                s.Package.Count, s.Package.ChargeableWeightKg, s.Status == ShipmentStatus.ReturnInitiated, s.ServiceType.ToString(), s.UpdatedUtc ?? s.BookedUtc))
            .ToListAsync(ct);
    }

    /// <summary>Who may see a manifest: administrators, and managers of its origin or destination branch.</summary>
    public async Task<bool> CanSeeManifestAsync(Guid id, OperatorScope scope, CancellationToken ct)
    {
        var m = await db.DispatchManifests.AsNoTracking().Where(x => x.Id == id).Select(x => new { x.OriginBranchId, x.DestinationBranchId }).SingleOrDefaultAsync(ct);
        return m is not null && (scope.CanRunBranch(m.OriginBranchId) || scope.CanRunBranch(m.DestinationBranchId));
    }

    private IQueryable<ManifestSummaryDto> Summaries(IQueryable<DispatchManifest> q) => q.Select(m => new ManifestSummaryDto(
        m.Id, m.Number, m.Status.ToString(),
        m.OriginBranchId, db.Branches.Where(b => b.Id == m.OriginBranchId).Select(b => b.Code).First(), db.Branches.Where(b => b.Id == m.OriginBranchId).Select(b => b.Name).First(),
        m.DestinationBranchId, db.Branches.Where(b => b.Id == m.DestinationBranchId).Select(b => b.Code).First(), db.Branches.Where(b => b.Id == m.DestinationBranchId).Select(b => b.Name).First(),
        db.Branches.Where(b => b.Id == m.DestinationBranchId).Select(b => b.Type.ToString()).First(),
        m.VehicleNumber, m.DriverName, m.Items.Count(), m.Items.Count(i => i.Status == ManifestItemStatus.Received), m.Items.Count(i => i.Status == ManifestItemStatus.Missing),
        m.CreatedUtc, m.DispatchedUtc, m.ClosedUtc, db.Users.Where(u => u.Id == m.CreatedByUserId).Select(u => u.DisplayName).FirstOrDefault()));

    private IQueryable<ManifestItemDto> Items(IQueryable<DispatchManifestItem> q) => q
        .Join(db.Shipments, i => i.ShipmentId, s => s.Id, (i, s) => new { i, s })
        .OrderBy(x => x.i.LoadedUtc)
        .Select(x => new ManifestItemDto(x.s.Id, x.s.TrackingNumber, x.s.Status.ToString(), x.i.Status.ToString(), x.s.OriginCity, x.s.DestinationCity,
            x.s.Package.Count, x.s.Package.ChargeableWeightKg, x.s.PaymentMode.ToString(), x.s.CodAmount, x.i.LoadedUtc, x.i.ReceivedUtc,
            x.s.Status == ShipmentStatus.ReturnInitiated || x.s.ReturnInitiatedUtc != null));

    // ------------------------------------------------------------------ shipment operations panel

    public async Task<ShipmentOperationsDto> ShipmentOperationsAsync(Shipment s, CancellationToken ct)
    {
        var o = Options;
        var handling = await db.Branches.AsNoTracking().Where(b => b.Id == s.HandlingBranchId).Select(b => new { b.Name, b.Code }).SingleOrDefaultAsync(ct);
        var userIds = s.Events.Select(e => e.RecordedByUserId).Concat(s.DeliveryAttempts.Select(a => a.AgentUserId)).Concat(s.PickupAttempts.Select(p => p.StaffUserId))
            .Where(x => x is not null).Distinct().ToList();
        var names = await db.Users.AsNoTracking().Where(u => userIds.Contains(u.Id)).ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
        var branchIds = s.Events.Where(e => e.BranchId is not null).Select(e => e.BranchId!.Value).Distinct().ToList();
        var codes = await db.Branches.AsNoTracking().Where(b => branchIds.Contains(b.Id)).ToDictionaryAsync(b => b.Id, b => b.Code, ct);
        string? Name(string? id) => id is not null && names.TryGetValue(id, out var n) ? n : null;

        var history = s.Events.OrderBy(e => e.OccurredUtc).Select(e => new ShipmentEventDto(e.Status.ToString(), e.Location, e.Description, Utc(e.OccurredUtc)!.Value,
            Name(e.RecordedByUserId), e.BranchId is { } bid && codes.TryGetValue(bid, out var code) ? code : null)).ToList();
        var attempts = s.DeliveryAttempts.OrderBy(a => a.Number).Select(a => new DeliveryAttemptDto(a.Number, Name(a.AgentUserId), Utc(a.StartedUtc)!.Value, Utc(a.CompletedUtc),
            a.Outcome.ToString(), a.FailureReason is { } r ? OperationReasons.Text(r) : null, a.Note, a.NextAttemptDate, a.OtpIssued, a.OtpVerifiedUtc is not null, a.OtpSendCount)).ToList();
        var pickups = s.PickupAttempts.OrderBy(p => p.Number).Select(p => new PickupAttemptDto(p.Number, Name(p.StaffUserId), Utc(p.AttemptedUtc)!.Value, p.Outcome.ToString(),
            p.FailureReason is { } r ? OperationReasons.Text(r) : null, p.Note)).ToList();
        var manifests = await db.DispatchManifestItems.AsNoTracking().Where(i => i.ShipmentId == s.Id)
            .Join(db.DispatchManifests, i => i.ManifestId, m => m.Id, (i, m) => new { i, m })
            .OrderBy(x => x.m.CreatedUtc)
            .Select(x => new ManifestRefDto(x.m.Id, x.m.Number, x.m.Status.ToString(),
                db.Branches.Where(b => b.Id == x.m.OriginBranchId).Select(b => b.Code).First(),
                db.Branches.Where(b => b.Id == x.m.DestinationBranchId).Select(b => b.Code).First(), x.i.Status.ToString()))
            .ToListAsync(ct);
        var files = await db.ProofOfDeliveryFiles.AsNoTracking().Where(f => f.ShipmentId == s.Id).OrderBy(f => f.UploadedUtc).ToListAsync(ct);

        return new ShipmentOperationsDto(s.HandlingBranchId, handling?.Name, handling?.Code, s.HeldFromStatus?.ToString(),
            s.ReturnReason is { } rr ? OperationReasons.Text(rr) : null, Utc(s.ReturnInitiatedUtc), Utc(s.ReturnedUtc), s.ReturnReceivedBy,
            history, attempts, pickups, manifests, o.MaxDeliveryAttempts, o.OtpRequiredFor(s.PaymentMode), o.RequireSignature, o.RequirePhoto,
            o.MaxPhotosPerDelivery, o.MaxPhotoBytes, o.MaxSignatureBytes, files.Select(ShipmentOperations.ToDto).ToList());
    }

    private static bool ShipmentPolicyDelayed(ShipmentStatus status, DateOnly? expected, DateOnly today) =>
        !ShipmentLifecycle.IsTerminal(status) && expected.HasValue && expected.Value < today;

    private static DateTime? Utc(DateTime? value) => value is { } v ? DateTime.SpecifyKind(v, DateTimeKind.Utc) : null;
}
