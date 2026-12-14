using System.Data;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Operations;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace CourierTracking.Infrastructure.Delivery;

/// <summary>
/// Dispatch manifests move shipments between branches and hubs. The origin side creates a manifest, scans shipments onto
/// it and dispatches it (each shipment gets a dispatch event). The destination side scans shipments off it as they
/// arrive: custody moves to the receiving branch, and a delivery branch marks forward shipments Arrived at destination.
/// Closing with shortages puts unreceived shipments under investigation (status Lost) so they are never silently dropped.
/// </summary>
public sealed class ManifestService(IDbContextFactory<AppDbContext> dbFactory, OperationsClock clock, ITrackingUpdateNotifier trackingNotifier, ILogger<ManifestService> log)
{
    /// <summary>Statuses a shipment can be loaded in: forward shipments after pickup, and returns.</summary>
    internal static readonly ShipmentStatus[] LoadableStatuses =
        [ShipmentStatus.PickedUp, ShipmentStatus.ReceivedAtOrigin, ShipmentStatus.InTransit, ShipmentStatus.ArrivedAtDestination, ShipmentStatus.ReturnInitiated];

    public async Task<Guid> CreateAsync(CreateManifestRequest r, OperatorScope scope, CancellationToken ct)
    {
        var origin = scope.IsAdmin ? r.OriginBranchId : scope.BranchId;
        if (origin is not Guid originId) throw new DomainValidationException(scope.IsAdmin ? "Choose the branch the manifest leaves from." : "Your account is not assigned to a branch.");
        if (!scope.CanRunBranch(originId)) throw new BusinessRuleException("You can only create manifests for your own branch.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var branches = await db.Branches.Where(b => (b.Id == originId || b.Id == r.DestinationBranchId) && b.IsActive).Select(b => b.Id).ToListAsync(ct);
        if (!branches.Contains(originId)) throw new DomainValidationException("The origin branch is not active.");
        if (!branches.Contains(r.DestinationBranchId)) throw new DomainValidationException("Choose an active destination branch.");

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.Serializable, ct);
        var number = await NextNumberAsync(db, ct);
        var manifest = DispatchManifest.Create(number, originId, r.DestinationBranchId, scope.UserId, r.VehicleNumber, r.DriverName, r.Notes);
        db.DispatchManifests.Add(manifest);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return manifest.Id;
    }

    /// <summary>Scans a shipment onto an open manifest. It must be held by the origin branch and not be on another manifest. Returns the shipment id.</summary>
    public async Task<Guid> LoadAsync(Guid manifestId, string trackingNumber, OperatorScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Origin, ct);
        var s = await FindShipmentAsync(db, trackingNumber, ct);
        if (s.HandlingBranchId != m.OriginBranchId) throw new BusinessRuleException($"{s.TrackingNumber} is not at this manifest's origin branch.");
        if (!LoadableStatuses.Contains(s.Status))
            throw new BusinessRuleException($"{s.TrackingNumber} is {ShipmentLifecycle.Describe(s.Status)} and cannot be dispatched.");
        if (s.Status == ShipmentStatus.ReturnInitiated && s.HandlingBranchId == s.BranchId)
            throw new BusinessRuleException($"{s.TrackingNumber} is already back at its origin branch. Hand it back to the sender.");
        var other = await db.DispatchManifestItems.Where(i => i.ShipmentId == s.Id && i.Status == ManifestItemStatus.Loaded && i.ManifestId != m.Id)
            .Join(db.DispatchManifests, i => i.ManifestId, x => x.Id, (i, x) => x.Number).FirstOrDefaultAsync(ct);
        if (other is not null) throw new BusinessRuleException($"{s.TrackingNumber} is already on manifest {other}.");
        m.Load(s.Id);
        await SaveAsync(db, ct);
        await tx.CommitAsync(ct);
        return s.Id;
    }

    public async Task UnloadAsync(Guid manifestId, Guid shipmentId, OperatorScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Origin, ct);
        m.Unload(shipmentId);
        await SaveAsync(db, ct);
        await tx.CommitAsync(ct);
    }

    /// <summary>Dispatches the manifest and every shipment on it in one transaction.</summary>
    public async Task DispatchAsync(Guid manifestId, OperatorScope scope, CancellationToken ct)
    {
        List<string> numbers = [];
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Origin, ct);
            var ids = m.Items.Select(i => i.ShipmentId).ToList();
            foreach (var id in ids.OrderBy(x => x))
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.Shipments WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}", ct);
            var shipments = await db.Shipments.Where(s => ids.Contains(s.Id)).ToListAsync(ct);
            var destination = await db.Branches.Where(b => b.Id == m.DestinationBranchId).Select(b => new { b.Code, b.Name }).SingleAsync(ct);
            var location = await ShipmentOperations.LocationAsync(db, null, m.OriginBranchId, "Origin branch", ct);

            m.MarkDispatched(scope.UserId);
            foreach (var s in shipments.OrderBy(x => x.TrackingNumber, StringComparer.Ordinal))
            {
                // The shipment must still be where it was loaded and in a dispatchable state.
                if (s.HandlingBranchId != m.OriginBranchId || !LoadableStatuses.Contains(s.Status))
                    throw new BusinessRuleException($"{s.TrackingNumber} changed after it was loaded ({ShipmentLifecycle.Describe(s.Status)}). Remove it from the manifest and try again.");
                s.Dispatch(location, $"Dispatched to {destination.Name} ({destination.Code}) on manifest {m.Number}", ShipmentOperations.Actor(scope, s));
                numbers.Add(s.TrackingNumber);
            }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        foreach (var n in numbers) await NotifyAsync(n);
    }

    /// <summary>
    /// Scans a shipment off a dispatched manifest at the destination. Custody moves to the destination branch.
    /// Returns the shipment id and whether this receipt completed (closed) the manifest.
    /// </summary>
    public async Task<(Guid ShipmentId, bool ManifestClosed)> ReceiveAsync(Guid manifestId, string trackingNumber, OperatorScope scope, CancellationToken ct)
    {
        string number;
        Guid shipmentId;
        bool closed;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Destination, ct);
            var s = await FindShipmentAsync(db, trackingNumber, ct);
            var item = m.Items.FirstOrDefault(i => i.ShipmentId == s.Id) ?? throw new BusinessRuleException($"{s.TrackingNumber} is not on this manifest.");
            if (item.Status != ManifestItemStatus.Loaded) throw new BusinessRuleException($"{s.TrackingNumber} has already been received.");
            var branch = await db.Branches.Where(b => b.Id == m.DestinationBranchId).Select(b => new { b.Type, b.City }).SingleAsync(ct);
            closed = m.Receive(s.Id, scope.UserId);
            var actor = new EventActor(scope.UserId, m.DestinationBranchId);
            if (ShipmentLifecycle.IsHold(s.Status))
                s.ArriveDuringException(m.DestinationBranchId, branch.City, actor); // e.g. found after being reported lost
            else
                s.ArriveAt(m.DestinationBranchId, branch.Type != BranchType.Hub, branch.City, actor);
            // An agent of the previous branch can no longer deliver it.
            var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(a => a.ShipmentId == s.Id, ct);
            if (assignment is not null) { assignment.DeliveryAgentId = null; assignment.UpdatedUtc = clock.UtcNow; }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
            (number, shipmentId) = (s.TrackingNumber, s.Id);
        }
        await NotifyAsync(number);
        return (shipmentId, closed);
    }

    /// <summary>Closes a dispatched manifest. With shortages accepted, unreceived shipments are marked lost (under investigation).</summary>
    public async Task CloseAsync(Guid manifestId, bool acceptShortages, OperatorScope scope, CancellationToken ct)
    {
        List<string> numbers = [];
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Destination, ct);
            var missing = m.Close(acceptShortages, scope.UserId);
            foreach (var id in missing.OrderBy(x => x))
                await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.Shipments WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}", ct);
            var shipments = await db.Shipments.Where(s => missing.Contains(s.Id)).ToListAsync(ct);
            var location = await ShipmentOperations.LocationAsync(db, null, m.DestinationBranchId, "Destination branch", ct);
            foreach (var s in shipments.Where(s => s.Status != ShipmentStatus.Lost))
            {
                s.PlaceOnHold(ShipmentStatus.Lost, location, $"Not received on manifest {m.Number}", new EventActor(scope.UserId, m.DestinationBranchId));
                numbers.Add(s.TrackingNumber);
            }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        foreach (var n in numbers) await NotifyAsync(n);
    }

    public async Task CancelAsync(Guid manifestId, OperatorScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var m = await LoadManifestAsync(db, manifestId, scope, ManifestSide.Origin, ct);
        m.Cancel(scope.UserId);
        await SaveAsync(db, ct);
    }

    // ------------------------------------------------------------------ plumbing

    private enum ManifestSide { Origin, Destination }

    private async Task<DispatchManifest> LoadManifestAsync(AppDbContext db, Guid manifestId, OperatorScope scope, ManifestSide side, CancellationToken ct)
    {
        // Lock the manifest row so concurrent scans of the same manifest queue.
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.DispatchManifests WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {manifestId}", ct);
        var m = await db.DispatchManifests.Include(x => x.Items).SingleOrDefaultAsync(x => x.Id == manifestId, ct)
                ?? throw new KeyNotFoundException("Manifest not found.");
        var branch = side == ManifestSide.Origin ? m.OriginBranchId : m.DestinationBranchId;
        if (!scope.CanRunBranch(branch))
            throw new ForbiddenOperationException(side == ManifestSide.Origin
                ? "Only the dispatching branch can change this manifest."
                : "Only the receiving branch can receive this manifest.");
        return m;
    }

    private static async Task<Shipment> FindShipmentAsync(AppDbContext db, string trackingNumber, CancellationToken ct)
    {
        if (!TrackingNumber.TryNormalize(trackingNumber, out var number)) throw new DomainValidationException("Scan or enter a valid tracking number.");
        var id = await db.Shipments.Where(s => s.TrackingNumber == number).Select(s => (Guid?)s.Id).SingleOrDefaultAsync(ct)
                 ?? throw new BusinessRuleException($"No shipment {number} was found.");
        await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.Shipments WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}", ct);
        return await db.Shipments.SingleAsync(s => s.Id == id, ct);
    }

    /// <summary>Allocates MF-yyyyMMdd-NNN (business-local date). Runs inside the caller's serializable transaction.</summary>
    private async Task<string> NextNumberAsync(AppDbContext db, CancellationToken ct)
    {
        var day = clock.Today;
        var key = $"MF-{day:yyyyMMdd}";
        var seq = await db.DocumentSequences
            .FromSqlInterpolated($"SELECT [Key], [LastValue] FROM dbo.DocumentSequences WITH (UPDLOCK, HOLDLOCK) WHERE [Key] = {key}")
            .SingleOrDefaultAsync(ct);
        if (seq is null) { seq = new DocumentSequence { Key = key }; db.DocumentSequences.Add(seq); }
        seq.LastValue++;
        return $"{key}-{seq.LastValue:D3}";
    }

    private static async Task SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException("The manifest was changed by someone else at the same time. Reload it and try again."); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        { throw new BusinessRuleException("A shipment can be on only one manifest at a time. Reload the manifest and try again."); }
    }

    private async Task NotifyAsync(string trackingNumber)
    {
        try { await trackingNotifier.ShipmentUpdatedAsync(trackingNumber, CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Live tracking notification failed for {TrackingNumber}", trackingNumber); }
    }
}
