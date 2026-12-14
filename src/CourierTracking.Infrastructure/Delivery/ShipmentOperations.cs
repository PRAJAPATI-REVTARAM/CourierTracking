using System.Data;
using CourierTracking.Application.Common;
using CourierTracking.Application.Features.Deliveries;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;
using CourierTracking.Infrastructure.Queries;
using Microsoft.AspNetCore.Identity;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace CourierTracking.Infrastructure.Delivery;

/// <summary>
/// Pickup, line-haul, delivery, exception and return operations on single shipments, plus the bulk pickup scheduling and
/// delivery-run start. Each operation runs in its own short transaction on a fresh DbContext: the shipment row is locked
/// first (UPDLOCK), so competing requests queue and then see the committed state instead of failing on a stale version.
/// Live tracking pushes and delivery codes are sent after the commit; a failure there never undoes the operation.
/// </summary>
/// <remarks>Endpoints check role policies and <see cref="OperatorScope.CanOperateAsync"/> before calling; bulk methods check each shipment here.</remarks>
public sealed class ShipmentOperations(
    IDbContextFactory<AppDbContext> dbFactory,
    UserManager<AppUser> users,
    IOptions<DeliveryOptions> deliveryOptions,
    IDeliveryOtpSender otpSender,
    IFileStorage fileStorage,
    ITrackingUpdateNotifier trackingNotifier,
    TimeProvider time,
    ILogger<ShipmentOperations> log)
{
    public const int MaxBulkShipments = 100;
    private DeliveryOptions Options => deliveryOptions.Value;
    private DateTime UtcNow => time.GetUtcNow().UtcDateTime;

    // ------------------------------------------------------------------ pickup

    public Task ConfirmPickupAsync(Guid shipmentId, string? location, string? description, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
            if (assignment?.PickupStaffId is null) throw new BusinessRuleException("Assign pickup staff before recording pickup.");
            var place = await LocationAsync(db, location, s.HandlingBranchId, s.OriginCity, ct);
            // Retrying after success (e.g. the response was lost) is harmless: no second event is added.
            if (s.ConfirmPickup(place, Text(description, "Shipment picked up from sender"), assignment.PickupStaffId, Actor(scope, s)))
                assignment.PickedUpUtc = UtcNow;
            assignment.PickedUpUtc ??= UtcNow;
            assignment.UpdatedUtc = UtcNow;
        }, ct);

    public Task RecordPickupFailureAsync(Guid shipmentId, PickupFailureRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var reason = ParseEnum<PickupFailureReason>(r.ReasonCode, "Select a pickup failure reason.");
            var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
            var place = await LocationAsync(db, r.Location, s.HandlingBranchId, s.OriginCity, ct);
            s.RecordPickupFailure(reason, place, r.Note, assignment?.PickupStaffId ?? scope.UserId, Actor(scope, s));
            if (assignment is not null) assignment.UpdatedUtc = UtcNow;
        }, ct);

    /// <summary>Assigns pickup staff and a pickup time to several bookings, marking them Pickup scheduled.</summary>
    public async Task<int> SchedulePickupsAsync(SchedulePickupsRequest r, OperatorScope scope, CancellationToken ct)
    {
        var ids = CheckBulk(r.ShipmentIds);
        if (r.ScheduledUtc == default) throw new DomainValidationException("Choose the pickup date and time.");
        var scheduled = DateTime.SpecifyKind(r.ScheduledUtc, DateTimeKind.Utc);
        if (scheduled < UtcNow.AddHours(-1)) throw new DomainValidationException("The pickup time cannot be in the past.");

        var numbers = new List<string>();
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(db, ids, ct);
            var shipments = await db.Shipments.Where(x => ids.Contains(x.Id)).ToListAsync(ct);
            if (shipments.Count != ids.Count) throw new KeyNotFoundException("One or more shipments were not found.");
            var assignments = await db.ShipmentAssignments.Where(a => ids.Contains(a.ShipmentId)).ToDictionaryAsync(a => a.ShipmentId, ct);

            foreach (var s in shipments.OrderBy(x => x.TrackingNumber, StringComparer.Ordinal))
            {
                if (!scope.CanOperate(s.HandlingBranchId, null, null))
                    throw new BusinessRuleException($"{s.TrackingNumber} is not handled by your branch.");
                await AssigneeRules.EnsureAsync(users, r.PickupStaffId, [StaffRoles.Staff, StaffRoles.BranchManager], s.BranchId, "pickup staff", ct);
                if (!assignments.TryGetValue(s.Id, out var a)) { a = new ShipmentAssignment { ShipmentId = s.Id }; db.ShipmentAssignments.Add(a); }
                var place = await LocationAsync(db, null, s.HandlingBranchId, s.OriginCity, ct);
                try { s.SchedulePickup(place, Actor(scope, s)); }
                catch (BusinessRuleException ex) { throw new BusinessRuleException($"{s.TrackingNumber}: {ex.Message}"); }
                a.PickupStaffId = r.PickupStaffId;
                a.PickupScheduledUtc = scheduled;
                a.UpdatedUtc = UtcNow;
                numbers.Add(s.TrackingNumber);
            }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        foreach (var n in numbers) await NotifyAsync(n);
        return numbers.Count;
    }

    // ------------------------------------------------------------------ movement without a manifest

    /// <summary>Origin hub scan after pickup (hub operation).</summary>
    public Task ReceiveAtOriginAsync(Guid shipmentId, string? location, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            s.ReceiveAtOrigin(await LocationAsync(db, location, s.HandlingBranchId, s.OriginCity, ct), Actor(scope, s));
        }, ct);

    /// <summary>
    /// Dispatch from the handling branch without a manifest, for shipments delivered by the branch that picked them up.
    /// Shipments moving to another branch go on a dispatch manifest instead.
    /// </summary>
    public Task DispatchAsync(Guid shipmentId, string? location, string? description, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            if (s.Status == ShipmentStatus.InTransit && await OnActiveManifestAsync(db, shipmentId, ct) is null)
                return; // already dispatched: retrying is harmless
            await EnsureNotOnManifestAsync(db, s, ct);
            var place = await LocationAsync(db, location, s.HandlingBranchId, s.OriginCity, ct);
            s.Dispatch(place, Text(description, "Dispatched for delivery"), Actor(scope, s));
            var assignment = await AssignmentAsync(db, shipmentId, ct);
            assignment.DispatchedUtc ??= UtcNow;
            assignment.UpdatedUtc = UtcNow;
        }, ct);

    // ------------------------------------------------------------------ delivery

    /// <summary>Sends one shipment out with its assigned agent (first attempt or a retry after a failed attempt).</summary>
    public Task StartDeliveryAsync(Guid shipmentId, string? location, string? description, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
            if (assignment?.DeliveryAgentId is null) throw new BusinessRuleException("Assign a delivery agent before delivery.");
            await StartAttemptAsync(db, s, assignment, assignment.DeliveryAgentId, location, description, scope, after, ct);
        }, ct);

    /// <summary>Assigns an agent and sends every listed shipment out for delivery, all or nothing.</summary>
    public async Task<StartRunResultDto> StartRunAsync(StartRunRequest r, OperatorScope scope, CancellationToken ct)
    {
        var ids = CheckBulk(r.ShipmentIds);
        if (string.IsNullOrWhiteSpace(r.AgentId)) throw new DomainValidationException("Choose the delivery agent.");
        var after = new AfterCommit();
        var numbers = new List<string>();
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(db, ids, ct);
            var shipments = await db.Shipments.Include(x => x.DeliveryAttempts).AsSplitQuery().Where(x => ids.Contains(x.Id)).ToListAsync(ct);
            if (shipments.Count != ids.Count) throw new KeyNotFoundException("One or more shipments were not found.");
            var assignments = await db.ShipmentAssignments.Where(a => ids.Contains(a.ShipmentId)).ToDictionaryAsync(a => a.ShipmentId, ct);

            foreach (var s in shipments.OrderBy(x => x.TrackingNumber, StringComparer.Ordinal))
            {
                if (!scope.CanOperate(s.HandlingBranchId, null, null))
                    throw new BusinessRuleException($"{s.TrackingNumber} is not handled by your branch.");
                if (!assignments.TryGetValue(s.Id, out var a)) { a = new ShipmentAssignment { ShipmentId = s.Id }; db.ShipmentAssignments.Add(a); }
                try { await StartAttemptAsync(db, s, a, r.AgentId, r.Location, null, scope, after, ct); }
                catch (BusinessRuleException ex) { throw new BusinessRuleException($"{s.TrackingNumber}: {ex.Message}"); }
                numbers.Add(s.TrackingNumber);
            }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        var sent = await SendCodesAsync(after);
        foreach (var n in numbers) await NotifyAsync(n);
        return new StartRunResultDto(numbers.Count, sent);
    }

    private async Task StartAttemptAsync(AppDbContext db, Shipment s, ShipmentAssignment assignment, string agentId, string? location, string? description,
        OperatorScope scope, AfterCommit after, CancellationToken ct)
    {
        await EnsureNotOnManifestAsync(db, s, ct);
        // Custody may have moved since the agent was assigned: the agent must work at the branch holding the shipment.
        await AssigneeRules.EnsureAsync(users, agentId, [StaffRoles.DeliveryAgent], s.HandlingBranchId, "delivery agent", ct);
        var place = await LocationAsync(db, location, s.HandlingBranchId, s.DestinationCity, ct);
        var attempt = s.StartDeliveryAttempt(agentId, place, Text(description, "Out for delivery"), Options.MaxDeliveryAttempts, Actor(scope, s));
        assignment.DeliveryAgentId = agentId;
        assignment.OutForDeliveryUtc = UtcNow;
        assignment.UpdatedUtc = UtcNow;
        if (Options.OtpRequiredFor(s.PaymentMode)) IssueCode(s, attempt, after);
    }

    public Task RecordDeliveryFailureAsync(Guid shipmentId, DeliveryFailureRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            // Older clients send only { location, description }: that is recorded as reason Other with the description as note.
            var reason = string.IsNullOrWhiteSpace(r.ReasonCode) ? DeliveryFailureReason.Other : ParseEnum<DeliveryFailureReason>(r.ReasonCode, "Select a delivery failure reason.");
            var note = string.IsNullOrWhiteSpace(r.Note) ? r.Description : r.Note;
            if (reason == DeliveryFailureReason.Other && string.IsNullOrWhiteSpace(note))
                throw new DomainValidationException("Describe what happened when the reason is Other.");
            if (r.NextAttemptDate is { } next && next < DateOnly.FromDateTime(UtcNow.AddDays(-1)))
                throw new DomainValidationException("The next attempt date cannot be in the past.");
            var place = await LocationAsync(db, r.Location, s.HandlingBranchId, s.DestinationCity, ct);
            s.RecordDeliveryFailure(reason, place, note, r.NextAttemptDate, Actor(scope, s));
        }, ct);

    /// <summary>Sends a new delivery code for the open attempt (replacing the previous one).</summary>
    public Task ResendOtpAsync(Guid shipmentId, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            if (!Options.OtpRequiredFor(s.PaymentMode)) throw new BusinessRuleException("This shipment does not need a delivery code.");
            var agentId = await db.ShipmentAssignments.Where(a => a.ShipmentId == shipmentId).Select(a => a.DeliveryAgentId).SingleOrDefaultAsync(ct);
            IssueCode(s, s.CurrentDeliveryAttempt(agentId), after);
        }, ct, notify: false);

    /// <summary>Confirms delivery with proof: recipient, optional relationship, delivery code, signature, photos and COD confirmation.</summary>
    public Task DeliverAsync(Guid shipmentId, PodRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var o = Options;
            if (s.Status != ShipmentStatus.OutForDelivery) throw new BusinessRuleException("Shipment must be out for delivery before it can be delivered.");
            if (await db.ProofsOfDelivery.AnyAsync(x => x.ShipmentId == shipmentId, ct)) throw new BusinessRuleException("Proof of delivery has already been recorded.");
            var recipient = (r.RecipientName ?? "").Trim();
            if (recipient.Length == 0) throw new DomainValidationException("Recipient name is required.");
            if (recipient.Length > Shipment.MaxPersonNameLength) throw new DomainValidationException($"Recipient name cannot exceed {Shipment.MaxPersonNameLength} characters.");
            RecipientRelationship? relationship = string.IsNullOrWhiteSpace(r.Relationship) ? null : ParseEnum<RecipientRelationship>(r.Relationship, "Select the recipient's relationship.");
            var notes = string.IsNullOrWhiteSpace(r.Notes) ? null : r.Notes.Trim();
            if (notes?.Length > 1000) throw new DomainValidationException("Delivery notes cannot exceed 1000 characters.");
            var legacyKey = string.IsNullOrWhiteSpace(r.ProofStorageKey) ? null : r.ProofStorageKey.Trim();
            if (legacyKey?.Length > 500) throw new DomainValidationException("The proof reference cannot exceed 500 characters.");

            var assignment = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
            if (assignment?.DeliveryAgentId is null) throw new BusinessRuleException("No delivery agent is assigned.");

            // Signature and photos: uploaded earlier for this shipment, not yet used, of the right kind.
            var wanted = new List<Guid>();
            if (r.SignatureFileId is { } sig) wanted.Add(sig);
            var photoIds = (r.PhotoFileIds ?? []).Distinct().ToList();
            if (photoIds.Count > o.MaxPhotosPerDelivery) throw new DomainValidationException($"Attach at most {o.MaxPhotosPerDelivery} photos.");
            wanted.AddRange(photoIds);
            var files = await db.ProofOfDeliveryFiles.Where(f => wanted.Contains(f.Id)).ToListAsync(ct);
            if (files.Count != wanted.Distinct().Count() || files.Any(f => f.ShipmentId != shipmentId || f.ProofOfDeliveryId is not null))
                throw new BusinessRuleException("One or more proof files are not available for this shipment. Upload them again.");
            if (r.SignatureFileId is { } signatureId && files.Single(f => f.Id == signatureId).Kind != PodFileKinds.Signature)
                throw new DomainValidationException("The signature file is not a signature.");
            if (files.Any(f => photoIds.Contains(f.Id) && f.Kind != PodFileKinds.Photo))
                throw new DomainValidationException("Only photos can be attached as delivery photos.");
            if (o.RequireSignature && r.SignatureFileId is null) throw new DomainValidationException("Capture the recipient's signature.");
            if (o.RequirePhoto && photoIds.Count == 0) throw new DomainValidationException("Attach a delivery photo.");

            // Cash on delivery: the agent confirms the full amount was collected. Short collections are failed attempts (reason CodNotReady).
            decimal? cod = null;
            if (s.PaymentMode == PaymentMode.CashOnDelivery)
            {
                if (r.CodCollected is not { } collected) throw new DomainValidationException($"Confirm the cash collected ({s.CodAmount:0.00}).");
                if (collected != s.CodAmount) throw new BusinessRuleException($"Collect the full COD amount of {s.CodAmount:0.00}, or record a failed attempt with reason 'Cash not ready'.");
                cod = collected;
            }
            else if (r.CodCollected is not null and not 0) throw new DomainValidationException("This shipment is not cash on delivery.");

            // Delivery code last, so wrong codes are only counted for otherwise complete proofs. Failed checks are saved.
            var otpRequired = o.OtpRequiredFor(s.PaymentMode);
            if (otpRequired)
            {
                var attempt = s.CurrentDeliveryAttempt(assignment.DeliveryAgentId);
                var check = attempt.VerifyOtp(r.Otp, UtcNow, o.OtpMaxChecks);
                if (check != OtpCheck.Verified) throw new CommitThenFail(OtpMessage(check, o.OtpMaxChecks - attempt.OtpFailedChecks));
            }

            s.Deliver(recipient, otpRequired, Actor(scope, s));
            var pod = new ProofOfDelivery
            {
                ShipmentId = shipmentId, RecipientName = recipient, DeliveryNotes = notes, ProofStorageKey = legacyKey,
                RecordedByUserId = scope.UserId, ReceivedUtc = UtcNow, Relationship = relationship?.ToString(), OtpVerified = otpRequired, CodCollected = cod,
            };
            db.ProofsOfDelivery.Add(pod);
            foreach (var f in files) { f.ProofOfDeliveryId = pod.Id; f.AttachedUtc = UtcNow; }
            // Phase 7: the cash now has to reach the branch and then the sender (COD reconciliation).
            if (cod is > 0) db.CodCollections.Add(CodCollection.Collect(shipmentId, cod.Value, UtcNow, scope.UserId, s.HandlingBranchId));
        }, ct);

    private static string OtpMessage(OtpCheck check, int remaining) => check switch
    {
        OtpCheck.Incorrect => $"The delivery code is not correct. {remaining} attempt(s) left.",
        OtpCheck.Expired => "The delivery code has expired. Send a new code to the recipient.",
        OtpCheck.TooManyAttempts => "Too many incorrect codes. Send a new code to the recipient, or record the attempt as failed.",
        _ => "No delivery code has been sent for this attempt. Send the code to the recipient first.",
    };

    private void IssueCode(Shipment s, DeliveryAttempt attempt, AfterCommit after)
    {
        var code = attempt.IssueOtp(UtcNow, TimeSpan.FromHours(Options.OtpValidityHours));
        after.Codes.Add(new DeliveryOtpMessage(s.TrackingNumber, s.Receiver.Name, s.Receiver.Mobile, s.Receiver.Email, code, attempt.OtpExpiresUtc!.Value));
    }

    // ------------------------------------------------------------------ exceptions and returns (hub operations)

    public Task PlaceOnHoldAsync(Guid shipmentId, HoldRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var type = ParseEnum<ShipmentStatus>(r.Type, "Choose on hold, address issue, damaged or lost.");
            await EnsureNotOnManifestAsync(db, s, ct, allowDispatchedLoss: type == ShipmentStatus.Lost);
            s.PlaceOnHold(type, await LocationAsync(db, r.Location, s.HandlingBranchId, s.OriginCity, ct), r.Reason, Actor(scope, s));
        }, ct);

    public Task ResumeAsync(Guid shipmentId, ResumeRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            s.ResumeFromHold(await LocationAsync(db, r.Location, s.HandlingBranchId, s.OriginCity, ct), r.Note, Actor(scope, s));
        }, ct);

    public Task InitiateReturnAsync(Guid shipmentId, ReturnRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            var reason = ParseEnum<ReturnReason>(r.ReasonCode, "Select a return reason.");
            await EnsureNotOnManifestAsync(db, s, ct);
            s.InitiateReturn(reason, await LocationAsync(db, r.Location, s.HandlingBranchId, s.DestinationCity, ct), r.Note, Actor(scope, s));
        }, ct);

    public Task CompleteReturnAsync(Guid shipmentId, CompleteReturnRequest r, OperatorScope scope, CancellationToken ct) =>
        InShipmentAsync(shipmentId, async (db, s, after) =>
        {
            await EnsureNotOnManifestAsync(db, s, ct);
            s.CompleteReturn(r.ReceivedBy, await LocationAsync(db, r.Location, s.HandlingBranchId, s.OriginCity, ct), Actor(scope, s));
        }, ct);

    // ------------------------------------------------------------------ proof-of-delivery files

    /// <summary>
    /// Validates and stores an uploaded signature or photo for a shipment that is out for delivery. Only JPEG and PNG are
    /// accepted (decided by the bytes, not the name or declared type); metadata such as EXIF GPS is removed.
    /// </summary>
    public async Task<PodFileDto> UploadPodFileAsync(Guid shipmentId, string kind, byte[] content, OperatorScope scope, CancellationToken ct)
    {
        var o = Options;
        kind = kind?.Trim() ?? "";
        if (kind.Equals(PodFileKinds.Signature, StringComparison.OrdinalIgnoreCase)) kind = PodFileKinds.Signature;
        else if (kind.Equals(PodFileKinds.Photo, StringComparison.OrdinalIgnoreCase)) kind = PodFileKinds.Photo;
        else throw new DomainValidationException("Choose Signature or Photo.");
        var limit = kind == PodFileKinds.Signature ? o.MaxSignatureBytes : o.MaxPhotoBytes;
        if (content.Length == 0) throw new DomainValidationException("The file is empty.");
        if (content.Length > limit) throw new DomainValidationException($"The file is larger than {limit / 1024:N0} KB.");
        var image = ImageSanitizer.TrySanitize(content, out var error) ?? throw new DomainValidationException(error ?? "The file is not an accepted image.");

        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var status = await db.Shipments.Where(x => x.Id == shipmentId).Select(x => (ShipmentStatus?)x.Status).SingleOrDefaultAsync(ct)
                     ?? throw new KeyNotFoundException("Shipment not found.");
        if (status != ShipmentStatus.OutForDelivery) throw new BusinessRuleException("Proof files can only be added while the shipment is out for delivery.");
        if (await db.ProofOfDeliveryFiles.CountAsync(f => f.ShipmentId == shipmentId && f.ProofOfDeliveryId == null, ct) >= ProofOfDeliveryFile.MaxStagedPerShipment)
            throw new BusinessRuleException("Too many unused files for this shipment. Remove some before uploading more.");

        var now = UtcNow;
        var file = new ProofOfDeliveryFile
        {
            ShipmentId = shipmentId, Kind = kind, ContentType = image.ContentType, SizeBytes = image.Content.Length,
            Width = image.Width, Height = image.Height, UploadedByUserId = scope.UserId, UploadedUtc = now,
        };
        file.StorageKey = $"pod/{now:yyyy}/{now:MM}/{shipmentId:N}/{file.Id:N}.{image.Extension}";
        await fileStorage.SaveAsync(file.StorageKey, image.Content, ct);
        try
        {
            db.ProofOfDeliveryFiles.Add(file);
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            await fileStorage.DeleteAsync(file.StorageKey, CancellationToken.None);
            throw;
        }
        return ToDto(file);
    }

    /// <summary>Removes an uploaded file that has not been used in a delivery.</summary>
    public async Task DeletePodFileAsync(Guid shipmentId, Guid fileId, OperatorScope scope, CancellationToken ct)
    {
        await using var db = await dbFactory.CreateDbContextAsync(ct);
        var file = await db.ProofOfDeliveryFiles.SingleOrDefaultAsync(f => f.Id == fileId && f.ShipmentId == shipmentId, ct)
                   ?? throw new KeyNotFoundException("File not found.");
        if (file.ProofOfDeliveryId is not null) throw new BusinessRuleException("This file is part of a recorded proof of delivery and cannot be removed.");
        if (!scope.IsAdmin && !scope.IsBranchManager && file.UploadedByUserId != scope.UserId)
            throw new BusinessRuleException("Only the person who uploaded the file or a manager can remove it.");
        db.ProofOfDeliveryFiles.Remove(file);
        await db.SaveChangesAsync(ct);
        await fileStorage.DeleteAsync(file.StorageKey, CancellationToken.None);
    }

    public static PodFileDto ToDto(ProofOfDeliveryFile f) =>
        new(f.Id, f.Kind, f.ContentType, f.SizeBytes, f.Width, f.Height, f.UploadedUtc, f.ProofOfDeliveryId is not null);

    // ------------------------------------------------------------------ plumbing

    private sealed class AfterCommit
    {
        public List<DeliveryOtpMessage> Codes { get; } = [];
    }

    /// <summary>Sends the delivery codes issued in a committed operation. Failures are logged; the agent can resend from the shipment page.</summary>
    private async Task<int> SendCodesAsync(AfterCommit after)
    {
        var sent = 0;
        foreach (var message in after.Codes)
        {
            try { await otpSender.SendAsync(message, CancellationToken.None); sent++; }
            catch (Exception ex) { log.LogWarning(ex, "Delivery code could not be sent for {TrackingNumber}", message.TrackingNumber); }
        }
        return sent;
    }

    /// <summary>Thrown inside an operation to keep its changes (e.g. a counted wrong code) and still report a failure.</summary>
    private sealed class CommitThenFail(string message) : Exception(message);

    private async Task InShipmentAsync(Guid shipmentId, Func<AppDbContext, Shipment, AfterCommit, Task> work, CancellationToken ct, bool notify = true)
    {
        var after = new AfterCommit();
        string trackingNumber;
        BusinessRuleException? deferred = null;
        await using (var db = await dbFactory.CreateDbContextAsync(ct))
        {
            await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
            await LockAsync(db, [shipmentId], ct);
            var shipment = await db.Shipments.Include(x => x.DeliveryAttempts).Include(x => x.PickupAttempts).AsSplitQuery()
                               .SingleOrDefaultAsync(x => x.Id == shipmentId, ct)
                           ?? throw new KeyNotFoundException("Shipment not found.");
            trackingNumber = shipment.TrackingNumber;
            try { await work(db, shipment, after); }
            catch (CommitThenFail ex) { deferred = new BusinessRuleException(ex.Message); }
            await SaveAsync(db, ct);
            await tx.CommitAsync(ct);
        }
        if (deferred is not null) throw deferred;
        await SendCodesAsync(after);
        if (notify) await NotifyAsync(trackingNumber);
    }

    /// <summary>Locks shipment rows in a fixed order (by id) so concurrent bulk operations cannot deadlock.</summary>
    private static async Task LockAsync(AppDbContext db, IEnumerable<Guid> ids, CancellationToken ct)
    {
        foreach (var id in ids.Distinct().OrderBy(x => x))
            await db.Database.ExecuteSqlInterpolatedAsync($"SELECT [Id] FROM dbo.Shipments WITH (UPDLOCK, ROWLOCK) WHERE [Id] = {id}", ct);
    }

    private static async Task SaveAsync(AppDbContext db, CancellationToken ct)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateConcurrencyException) { throw new ConcurrencyConflictException("The shipment was changed by someone else at the same time. Reload it and check its latest status."); }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
        { throw new BusinessRuleException("The shipment was changed by someone else at the same time. Reload it and check its latest status."); }
    }

    private async Task NotifyAsync(string trackingNumber)
    {
        try { await trackingNotifier.ShipmentUpdatedAsync(trackingNumber, CancellationToken.None); }
        catch (Exception ex) { log.LogWarning(ex, "Live tracking notification failed for {TrackingNumber}", trackingNumber); }
    }

    internal static async Task<Guid?> OnActiveManifestAsync(AppDbContext db, Guid shipmentId, CancellationToken ct) =>
        await db.DispatchManifestItems.Where(i => i.ShipmentId == shipmentId && i.Status == ManifestItemStatus.Loaded)
            .Select(i => (Guid?)i.ManifestId).FirstOrDefaultAsync(ct);

    /// <summary>A shipment on an open or moving manifest is under the manifest's control until it is unloaded or received.</summary>
    internal static async Task EnsureNotOnManifestAsync(AppDbContext db, Shipment s, CancellationToken ct, bool allowDispatchedLoss = false)
    {
        var manifest = await db.DispatchManifestItems.Where(i => i.ShipmentId == s.Id && i.Status == ManifestItemStatus.Loaded)
            .Join(db.DispatchManifests, i => i.ManifestId, m => m.Id, (i, m) => new { m.Number, m.Status }).FirstOrDefaultAsync(ct);
        if (manifest is null) return;
        if (manifest.Status == ManifestStatus.Open)
            throw new BusinessRuleException($"The shipment is loaded on manifest {manifest.Number}. Remove it from the manifest first.");
        if (!allowDispatchedLoss)
            throw new BusinessRuleException($"The shipment is travelling on manifest {manifest.Number}. Receive it at the destination first.");
    }

    private static async Task<ShipmentAssignment> AssignmentAsync(AppDbContext db, Guid shipmentId, CancellationToken ct)
    {
        var a = await db.ShipmentAssignments.SingleOrDefaultAsync(x => x.ShipmentId == shipmentId, ct);
        if (a is null) { a = new ShipmentAssignment { ShipmentId = shipmentId }; db.ShipmentAssignments.Add(a); }
        return a;
    }

    /// <summary>The scan location: what the operator entered, else the handling branch's city, else the fallback city.</summary>
    internal static async Task<string> LocationAsync(AppDbContext db, string? entered, Guid? branchId, string fallback, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(entered)) return entered.Trim();
        var city = branchId is null ? null : await db.Branches.Where(b => b.Id == branchId).Select(b => b.City).SingleOrDefaultAsync(ct);
        return string.IsNullOrWhiteSpace(city) ? fallback : city;
    }

    internal static EventActor Actor(OperatorScope scope, Shipment s) => new(scope.UserId, s.HandlingBranchId);

    private static string Text(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value.Trim();

    internal static T ParseEnum<T>(string? value, string message) where T : struct, Enum =>
        !string.IsNullOrWhiteSpace(value) && !char.IsDigit(value.Trim()[0]) && Enum.TryParse<T>(value.Trim(), true, out var parsed) && Enum.IsDefined(parsed)
            ? parsed : throw new DomainValidationException(message);

    private static List<Guid> CheckBulk(List<Guid>? ids)
    {
        var distinct = (ids ?? []).Distinct().ToList();
        if (distinct.Count == 0) throw new DomainValidationException("Select at least one shipment.");
        if (distinct.Count > MaxBulkShipments) throw new DomainValidationException($"Select at most {MaxBulkShipments} shipments at a time.");
        return distinct;
    }
}

/// <summary>Who may be assigned to pickups and deliveries.</summary>
public static class AssigneeRules
{
    public static async Task EnsureAsync(UserManager<AppUser> users, string userId, string[] roles, Guid? branchId, string label, CancellationToken ct)
    {
        var user = await users.FindByIdAsync(userId) ?? throw new BusinessRuleException($"The selected {label} account does not exist.");
        var valid = false;
        foreach (var role in roles) valid |= await users.IsInRoleAsync(user, role);
        if (!valid) throw new BusinessRuleException($"The selected {label} must have the {string.Join(" or ", roles)} role.");
        if (branchId is null || user.BranchId != branchId) throw new BusinessRuleException($"The {label} must work at the branch handling the shipment.");
        if (user.LockoutEnd is { } end && end > DateTimeOffset.UtcNow) throw new BusinessRuleException($"The selected {label} account is locked.");
    }
}
