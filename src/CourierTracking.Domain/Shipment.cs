namespace CourierTracking.Domain;

/// <summary>
/// Shipment statuses. Values are stored by name; the Phase 6 statuses are appended so existing names and numbers
/// are unchanged.
/// </summary>
public enum ShipmentStatus
{
    Booked, PickedUp, InTransit, OutForDelivery, Delivered, DeliveryFailed, Returned, Cancelled,
    PickupScheduled, PickupFailed, ReceivedAtOrigin, ArrivedAtDestination, OnHold, AddressIssue, Damaged, Lost, ReturnInitiated,
}

/// <summary>Who recorded a tracking event, and at which branch. Both are optional for system and legacy events.</summary>
public sealed record EventActor(string? UserId, Guid? BranchId)
{
    public static readonly EventActor None = new(null, null);
}

public sealed class Shipment
{
    public const int MaxCancellationReasonLength = 500;
    public const int MaxNoteLength = 500;
    public const int MaxPersonNameLength = 160;

    private Shipment() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string TrackingNumber { get; private set; } = "";
    public ShipmentType ShipmentType { get; private set; } = ShipmentType.Parcel;
    public ServiceType ServiceType { get; private set; } = ServiceType.Standard;
    public TransportMode TransportMode { get; private set; } = TransportMode.Surface;
    public string? ReferenceNumber { get; private set; }
    public DateOnly? ExpectedDeliveryDate { get; private set; }
    public ContactDetails Sender { get; private set; } = new();
    public ContactDetails Receiver { get; private set; } = new();
    public string OriginCity { get; private set; } = "";
    public string DestinationCity { get; private set; } = "";
    public Guid? OriginCityId { get; private set; }
    public Guid? DestinationCityId { get; private set; }
    public PackageDetails Package { get; private set; } = new();
    public PaymentMode PaymentMode { get; private set; } = PaymentMode.Prepaid;
    public decimal CodAmount { get; private set; }
    /// <summary>The customer account the booking belongs to (Phase 11). The sender details are still stored on the shipment.</summary>
    public Guid? CustomerId { get; private set; }

    /// <summary>Booking (origin) branch. Fixed after pickup.</summary>
    public Guid? BranchId { get; private set; }

    /// <summary>Branch that currently holds the shipment and operates it. Moves when a dispatch manifest is received.</summary>
    public Guid? HandlingBranchId { get; private set; }

    public ShipmentStatus Status { get; private set; } = ShipmentStatus.Booked;

    /// <summary>For the exception statuses (on hold, address issue, damaged, lost): the status to resume to.</summary>
    public ShipmentStatus? HeldFromStatus { get; private set; }

    public DateTime BookedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? DeliveredUtc { get; private set; }
    public DateTime? UpdatedUtc { get; private set; }
    public DateTime? CancelledUtc { get; private set; }
    /// <summary>Internal reason recorded by staff. Never shown on public tracking.</summary>
    public string? CancellationReason { get; private set; }
    public string? CreatedByUserId { get; private set; }

    public ReturnReason? ReturnReason { get; private set; }
    public DateTime? ReturnInitiatedUtc { get; private set; }
    public DateTime? ReturnedUtc { get; private set; }
    /// <summary>Who received the returned shipment at origin. Internal.</summary>
    public string? ReturnReceivedBy { get; private set; }

    /// <summary>When customers were told the shipment is running late (sent once per shipment).</summary>
    public DateTime? DelayNotifiedUtc { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public ICollection<TrackingEvent> Events { get; private set; } = new List<TrackingEvent>();
    public ICollection<DeliveryAttempt> DeliveryAttempts { get; private set; } = new List<DeliveryAttempt>();
    public ICollection<PickupAttempt> PickupAttempts { get; private set; } = new List<PickupAttempt>();

    public string SenderName => Sender.Name;
    public string ReceiverName => Receiver.Name;

    /// <summary>Books a shipment with full details. The tracking number comes from the allocator.</summary>
    public static Shipment Book(string trackingNumber, ShipmentDetailsInput details, Guid? branchId, string? createdByUserId)
    {
        if (string.IsNullOrWhiteSpace(trackingNumber)) throw new DomainValidationException("A tracking number is required.");
        var shipment = new Shipment { TrackingNumber = trackingNumber, BranchId = branchId, HandlingBranchId = branchId, CreatedByUserId = createdByUserId };
        shipment.Apply(details);
        shipment.Events.Add(new TrackingEvent(shipment.Id, ShipmentStatus.Booked, shipment.OriginCity, "Shipment booked", new EventActor(createdByUserId, branchId)));
        return shipment;
    }

    /// <summary>Minimal booking (names and cities only), kept for development seed data and older callers.</summary>
    public static Shipment Create(string number, string sender, string receiver, string origin, string destination, Guid? branchId = null, Guid? originCityId = null, Guid? destinationCityId = null)
    {
        if (new[] { number, sender, receiver, origin, destination }.Any(string.IsNullOrWhiteSpace)) throw new DomainValidationException("All shipment fields are required.");
        return Book(number, new ShipmentDetailsInput(
            ShipmentType.Parcel, ServiceType.Standard, TransportMode.Surface, null, null,
            ContactDetails.NameOnly(sender), ContactDetails.NameOnly(receiver),
            new ShipmentRoute(origin, destination, originCityId, destinationCityId),
            PackageDetails.Default, PaymentMode.Prepaid, 0m), branchId, null);
    }

    // ------------------------------------------------------------------ booking details

    /// <summary>
    /// Edits booking details. <paramref name="editableStatuses"/> is the configured policy; it can only narrow
    /// <see cref="ShipmentLifecycle.EditableAtMost"/>. The route can only change before pickup.
    /// </summary>
    public void UpdateDetails(ShipmentDetailsInput details, IReadOnlySet<ShipmentStatus> editableStatuses)
    {
        if (ShipmentLifecycle.IsTerminal(Status) || !editableStatuses.Contains(Status))
            throw new BusinessRuleException($"Shipment details cannot be edited while the shipment is {ShipmentLifecycle.Describe(Status)}.");

        var routeChanged = details.Route.OriginCity != OriginCity || details.Route.DestinationCity != DestinationCity ||
                           details.Route.OriginCityId != OriginCityId || details.Route.DestinationCityId != DestinationCityId;
        if (routeChanged && !ShipmentLifecycle.IsBeforePickup(Status))
            throw new BusinessRuleException("Origin and destination can only be changed before pickup.");

        Apply(details);
        Touch();
    }

    /// <summary>
    /// Links the booking to a customer account, or removes the link. Allowed while the details can still be edited; the caller
    /// reprices the shipment, because customer pricing may differ.
    /// </summary>
    public void LinkCustomer(Guid? customerId)
    {
        if (CustomerId == customerId) return;
        if (ShipmentLifecycle.IsTerminal(Status))
            throw new BusinessRuleException($"The customer cannot be changed while the shipment is {ShipmentLifecycle.Describe(Status)}.");
        CustomerId = customerId;
        Touch();
    }

    /// <summary>
    /// Cancels the shipment and records an internal reason. <paramref name="cancellableStatuses"/> is the configured
    /// policy; the transition table itself only allows cancelling before pickup or straight after it.
    /// </summary>
    /// <summary>Records that the running-late message was queued. Returns false if it already was, or the shipment no longer qualifies.</summary>
    public bool MarkDelayNotified(DateTime nowUtc)
    {
        if (DelayNotifiedUtc is not null || ShipmentLifecycle.IsTerminal(Status)) return false;
        DelayNotifiedUtc = nowUtc;
        return true;
    }

    public void Cancel(string reason, string location, IReadOnlySet<ShipmentStatus> cancellableStatuses, EventActor? actor = null)
    {
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainValidationException("A cancellation reason is required.");
        if (reason.Trim().Length > MaxCancellationReasonLength) throw new DomainValidationException($"The cancellation reason cannot exceed {MaxCancellationReasonLength} characters.");
        if (ShipmentLifecycle.IsTerminal(Status)) throw new BusinessRuleException($"A {ShipmentLifecycle.Describe(Status)} shipment cannot be cancelled.");
        if (ShipmentLifecycle.IsHold(Status)) throw new BusinessRuleException("Resume the shipment from its exception before cancelling it.");
        if (!cancellableStatuses.Contains(Status) || !ShipmentLifecycle.CanTransition(Status, ShipmentStatus.Cancelled))
            throw new BusinessRuleException($"Shipments cannot be cancelled once they are {ShipmentLifecycle.Describe(Status)}. Use the return workflow instead.");

        SetStatus(ShipmentStatus.Cancelled, string.IsNullOrWhiteSpace(location) ? OriginCity : location, "Shipment cancelled", actor);
        CancellationReason = reason.Trim();
        CancelledUtc = DateTime.UtcNow;
    }

    /// <summary>Moves a shipment to another booking branch before pickup. The handling branch follows.</summary>
    public void ChangeBranch(Guid? branchId)
    {
        if (!ShipmentLifecycle.IsBeforePickup(Status))
            throw new BusinessRuleException("The branch can only be changed before pickup is confirmed.");

        BranchId = branchId;
        HandlingBranchId = branchId;
        Touch();
    }

    // ------------------------------------------------------------------ plain moves

    /// <summary>
    /// Records a plain move along the transition table (pickup, origin hub receipt, dispatch, arrival).
    /// Moves with their own rules (scheduling, failures, delivery, holds, returns, cancellation) use their
    /// dedicated methods and are refused here.
    /// </summary>
    public void Advance(ShipmentStatus next, string location, string description, EventActor? actor = null)
    {
        if (ShipmentLifecycle.IsTerminal(Status)) throw new BusinessRuleException("Terminal shipments cannot be updated.");
        if (!ShipmentLifecycle.CanTransition(Status, next)) throw new BusinessRuleException($"Invalid transition {Status} -> {next}.");
        if (ShipmentLifecycle.HasDedicatedOperation(next))
            throw new BusinessRuleException($"A shipment is marked {ShipmentLifecycle.Describe(next)} through its own operation, not a plain status change.");
        Require(location, description);
        SetStatus(next, location, description, actor);
    }

    /// <summary>Sets or changes the pickup time. A booked (or failed) pickup becomes scheduled; a scheduled one is rescheduled.</summary>
    /// <returns>True when the status changed (a public event was added).</returns>
    public bool SchedulePickup(string location, EventActor? actor = null)
    {
        switch (Status)
        {
            case ShipmentStatus.PickupScheduled:
                Touch();
                return false;
            case ShipmentStatus.Booked or ShipmentStatus.PickupFailed:
                SetStatus(ShipmentStatus.PickupScheduled, Fallback(location, OriginCity), "Pickup scheduled", actor);
                return true;
            default:
                throw new BusinessRuleException($"A pickup can only be scheduled before collection. The shipment is {ShipmentLifecycle.Describe(Status)}.");
        }
    }

    /// <summary>Confirms collection from the sender. Retrying after success is harmless (returns false).</summary>
    public bool ConfirmPickup(string location, string description, string? staffUserId, EventActor? actor = null)
    {
        if (Status == ShipmentStatus.PickedUp) return false;
        if (!ShipmentLifecycle.IsBeforePickup(Status))
            throw new BusinessRuleException($"Pickup can only be confirmed before collection. The shipment is {ShipmentLifecycle.Describe(Status)}.");
        Require(location, description);
        PickupAttempts.Add(PickupAttempt.Succeeded(Id, PickupAttempts.Count + 1, staffUserId));
        SetStatus(ShipmentStatus.PickedUp, location, description, actor);
        return true;
    }

    /// <summary>Records an unsuccessful pickup visit. The pickup can then be rescheduled, retried or the booking cancelled.</summary>
    public void RecordPickupFailure(PickupFailureReason reason, string location, string? note, string? staffUserId, EventActor? actor = null)
    {
        if (Status is not (ShipmentStatus.Booked or ShipmentStatus.PickupScheduled))
            throw new BusinessRuleException($"A failed pickup can only be recorded for a booking awaiting collection. The shipment is {ShipmentLifecycle.Describe(Status)}.");
        if (!Enum.IsDefined(reason)) throw new DomainValidationException("Select a pickup failure reason.");
        var cleanNote = CleanNote(note);
        PickupAttempts.Add(PickupAttempt.Failed(Id, PickupAttempts.Count + 1, staffUserId, reason, cleanNote));
        SetStatus(ShipmentStatus.PickupFailed, Fallback(location, OriginCity), WithNote($"Pickup attempt failed: {OperationReasons.Text(reason)}", cleanNote), actor);
    }

    // ------------------------------------------------------------------ network movement

    /// <summary>Hub scan at the origin branch after pickup.</summary>
    public void ReceiveAtOrigin(string location, EventActor? actor = null)
    {
        if (Status != ShipmentStatus.PickedUp)
            throw new BusinessRuleException($"Only picked-up shipments can be received at the origin hub. The shipment is {ShipmentLifecycle.Describe(Status)}.");
        Require(location, "x");
        SetStatus(ShipmentStatus.ReceivedAtOrigin, location, "Received at origin hub", actor);
    }

    /// <summary>
    /// Dispatches the shipment from its handling branch. Forward shipments become In transit; a shipment already in
    /// transit (leaving a hub) or a return keeps its status and gets a scan event.
    /// </summary>
    public void Dispatch(string location, string description, EventActor? actor = null)
    {
        Require(location, description);
        switch (Status)
        {
            case ShipmentStatus.PickedUp or ShipmentStatus.ReceivedAtOrigin or ShipmentStatus.ArrivedAtDestination:
                SetStatus(ShipmentStatus.InTransit, location, description, actor);
                break;
            case ShipmentStatus.InTransit or ShipmentStatus.ReturnInitiated:
                AddScan(location, description, actor);
                break;
            default:
                throw new BusinessRuleException($"A {ShipmentLifecycle.Describe(Status)} shipment cannot be dispatched.");
        }
    }

    /// <summary>
    /// The shipment reached <paramref name="branchId"/>, which now handles it. At a delivery branch a forward shipment
    /// becomes Arrived at destination; at a hub, or for a return, it keeps its status and gets a scan event.
    /// </summary>
    public void ArriveAt(Guid branchId, bool isDeliveryBranch, string location, EventActor? actor = null)
    {
        Require(location, "x");
        switch (Status)
        {
            case ShipmentStatus.InTransit when isDeliveryBranch:
                SetStatus(ShipmentStatus.ArrivedAtDestination, location, "Arrived at destination branch", actor);
                break;
            case ShipmentStatus.InTransit:
                AddScan(location, "Received at hub", actor);
                break;
            case ShipmentStatus.ReturnInitiated:
                AddScan(location, branchId == BranchId ? "Return arrived at origin branch" : "Return received at hub", actor);
                break;
            default:
                throw new BusinessRuleException($"A {ShipmentLifecycle.Describe(Status)} shipment cannot be received from a manifest.");
        }
        HandlingBranchId = branchId;
    }

    /// <summary>
    /// A shipment with an open exception (for example reported lost) reached a branch on a manifest. Custody moves and the
    /// arrival is recorded; the exception stays open until the team resolves it.
    /// </summary>
    public void ArriveDuringException(Guid branchId, string location, EventActor? actor = null)
    {
        if (!ShipmentLifecycle.IsHold(Status)) throw new BusinessRuleException("The shipment has no open exception.");
        Require(location, "x");
        AddScan(location, "Received at branch while an exception is open", actor);
        HandlingBranchId = branchId;
    }

    // ------------------------------------------------------------------ delivery

    public DeliveryAttempt? OpenAttempt => DeliveryAttempts.FirstOrDefault(a => a.Outcome == AttemptOutcome.Pending);
    public int FailedDeliveryAttempts => DeliveryAttempts.Count(a => a.Outcome == AttemptOutcome.Failed);

    /// <summary>
    /// The open attempt of a shipment that is out for delivery. Shipments sent out before attempts were recorded get one,
    /// so a delivery code can still be issued for them. Requires <see cref="DeliveryAttempts"/> to be loaded.
    /// </summary>
    public DeliveryAttempt CurrentDeliveryAttempt(string? agentUserId)
    {
        if (Status != ShipmentStatus.OutForDelivery)
            throw new BusinessRuleException($"The shipment is not out for delivery. It is {ShipmentLifecycle.Describe(Status)}.");
        return OpenAttempt ?? AdoptLegacyAttempt(agentUserId);
    }

    /// <summary>Sends the shipment out with an agent and opens a delivery attempt. Requires <see cref="DeliveryAttempts"/> to be loaded.</summary>
    public DeliveryAttempt StartDeliveryAttempt(string agentUserId, string location, string description, int maxAttempts, EventActor? actor = null)
    {
        if (string.IsNullOrWhiteSpace(agentUserId)) throw new BusinessRuleException("Assign a delivery agent before delivery.");
        if (Status is not (ShipmentStatus.InTransit or ShipmentStatus.ArrivedAtDestination or ShipmentStatus.DeliveryFailed))
            throw new BusinessRuleException($"Only shipments at the delivery branch can go out for delivery. The shipment is {ShipmentLifecycle.Describe(Status)}.");
        if (FailedDeliveryAttempts >= maxAttempts)
            throw new BusinessRuleException($"The maximum of {maxAttempts} delivery attempts has been reached. Start a return to origin instead.");
        Require(location, description);

        var attempt = DeliveryAttempt.Start(Id, DeliveryAttempts.Count + 1, agentUserId);
        DeliveryAttempts.Add(attempt);
        SetStatus(ShipmentStatus.OutForDelivery, location, description, actor);
        return attempt;
    }

    /// <summary>Closes the open attempt as failed. <paramref name="nextAttemptDate"/> records a date the recipient asked for.</summary>
    public void RecordDeliveryFailure(DeliveryFailureReason reason, string location, string? note, DateOnly? nextAttemptDate, EventActor? actor = null)
    {
        if (Status != ShipmentStatus.OutForDelivery)
            throw new BusinessRuleException($"A failed delivery can only be recorded while the shipment is out for delivery. It is {ShipmentLifecycle.Describe(Status)}.");
        if (!Enum.IsDefined(reason)) throw new DomainValidationException("Select a delivery failure reason.");
        var cleanNote = CleanNote(note);
        var attempt = OpenAttempt ?? AdoptLegacyAttempt(actor?.UserId);
        attempt.Fail(reason, cleanNote, nextAttemptDate);
        SetStatus(ShipmentStatus.DeliveryFailed, Fallback(location, DestinationCity),
            WithNote($"Delivery attempt {attempt.Number} failed: {OperationReasons.Text(reason)}", cleanNote), actor);
    }

    /// <summary>
    /// Completes delivery. OTP checking (when required) happens before this through <see cref="DeliveryAttempt.VerifyOtp"/>;
    /// <paramref name="otpRequired"/> makes sure it was not skipped.
    /// </summary>
    public void Deliver(string recipientName, bool otpRequired, EventActor? actor = null)
    {
        if (Status != ShipmentStatus.OutForDelivery)
            throw new BusinessRuleException("Shipment must be out for delivery before it can be delivered.");
        if (string.IsNullOrWhiteSpace(recipientName)) throw new DomainValidationException("Recipient name is required.");
        if (recipientName.Trim().Length > MaxPersonNameLength) throw new DomainValidationException($"Recipient name cannot exceed {MaxPersonNameLength} characters.");
        var attempt = OpenAttempt ?? AdoptLegacyAttempt(actor?.UserId);
        if (otpRequired && attempt.OtpVerifiedUtc is null)
            throw new BusinessRuleException("Enter the delivery code (OTP) given by the recipient.");
        attempt.Succeed();
        SetStatus(ShipmentStatus.Delivered, DestinationCity, $"Delivered to {recipientName.Trim()}", actor);
        DeliveredUtc = DateTime.UtcNow;
    }

    // ------------------------------------------------------------------ exceptions

    /// <summary>Raises an exception status (on hold, address issue, damaged, lost). Resuming returns to the status before it.</summary>
    public void PlaceOnHold(ShipmentStatus holdStatus, string location, string reason, EventActor? actor = null)
    {
        if (!ShipmentLifecycle.IsHold(holdStatus)) throw new DomainValidationException("Choose on hold, address issue, damaged or lost.");
        if (string.IsNullOrWhiteSpace(reason)) throw new DomainValidationException("Describe the exception for the team.");
        if (ShipmentLifecycle.IsTerminal(Status)) throw new BusinessRuleException($"A {ShipmentLifecycle.Describe(Status)} shipment cannot be put on hold.");
        if (Status == ShipmentStatus.OutForDelivery) throw new BusinessRuleException("Record the outcome of the delivery attempt first.");
        if (Status == holdStatus) throw new BusinessRuleException($"The shipment is already marked {ShipmentLifecycle.Describe(holdStatus)}.");

        HeldFromStatus ??= Status; // switching between exceptions keeps the original status to resume to
        SetStatus(holdStatus, Fallback(location, CurrentCity), WithNote(ShipmentLifecycle.Describe(holdStatus), CleanNote(reason)), actor);
    }

    /// <summary>Clears the exception and restores the status the shipment had before it.</summary>
    public void ResumeFromHold(string location, string? note, EventActor? actor = null)
    {
        if (!ShipmentLifecycle.IsHold(Status) || HeldFromStatus is not { } previous)
            throw new BusinessRuleException("Only shipments with an open exception can be resumed.");
        HeldFromStatus = null;
        SetStatus(previous, Fallback(location, CurrentCity), WithNote("Exception resolved, shipment resumed", CleanNote(note)), actor);
    }

    // ------------------------------------------------------------------ return to origin

    /// <summary>Starts a return to the sender. Allowed after pickup, except while out for delivery.</summary>
    public void InitiateReturn(ReturnReason reason, string location, string? note, EventActor? actor = null)
    {
        if (!Enum.IsDefined(reason)) throw new DomainValidationException("Select a return reason.");
        var effective = ShipmentLifecycle.IsHold(Status) ? HeldFromStatus ?? Status : Status;
        if (!ShipmentLifecycle.CanTransition(effective, ShipmentStatus.ReturnInitiated))
            throw new BusinessRuleException(Status == ShipmentStatus.OutForDelivery
                ? "Record the outcome of the delivery attempt before starting a return."
                : ShipmentLifecycle.IsBeforePickup(effective)
                    ? "The shipment has not been picked up. Cancel the booking instead."
                    : $"A {ShipmentLifecycle.Describe(Status)} shipment cannot be returned.");

        HeldFromStatus = null;
        ReturnReason = reason;
        ReturnInitiatedUtc = DateTime.UtcNow;
        SetStatus(ShipmentStatus.ReturnInitiated, Fallback(location, CurrentCity), WithNote($"Return to origin started: {OperationReasons.Text(reason)}", CleanNote(note)), actor);
    }

    /// <summary>Hands the returned shipment back to the sender. It must be back at its booking branch.</summary>
    public void CompleteReturn(string receivedBy, string location, EventActor? actor = null)
    {
        if (Status != ShipmentStatus.ReturnInitiated) throw new BusinessRuleException("Only shipments being returned can be handed back to the sender.");
        if (string.IsNullOrWhiteSpace(receivedBy)) throw new DomainValidationException("Enter who received the returned shipment.");
        if (receivedBy.Trim().Length > MaxPersonNameLength) throw new DomainValidationException($"The name cannot exceed {MaxPersonNameLength} characters.");
        if (HandlingBranchId != BranchId)
            throw new BusinessRuleException("The return must reach the origin branch on a manifest before it is handed back to the sender.");
        ReturnedUtc = DateTime.UtcNow;
        ReturnReceivedBy = receivedBy.Trim();
        SetStatus(ShipmentStatus.Returned, Fallback(location, OriginCity), $"Returned to sender, received by {ReturnReceivedBy}", actor);
    }

    // ------------------------------------------------------------------ helpers

    /// <summary>Best guess of where the shipment is, for events recorded without a scan city.</summary>
    private string CurrentCity => Status is ShipmentStatus.Booked or ShipmentStatus.PickupScheduled or ShipmentStatus.PickupFailed or ShipmentStatus.PickedUp or ShipmentStatus.ReceivedAtOrigin
        ? OriginCity : DestinationCity;

    /// <summary>Shipments that went out before attempts were recorded have no open attempt; one is created so the outcome is kept.</summary>
    private DeliveryAttempt AdoptLegacyAttempt(string? agentUserId)
    {
        var attempt = DeliveryAttempt.Start(Id, DeliveryAttempts.Count + 1, agentUserId);
        DeliveryAttempts.Add(attempt);
        return attempt;
    }

    private void SetStatus(ShipmentStatus next, string location, string description, EventActor? actor)
    {
        Status = next;
        Touch();
        Events.Add(new TrackingEvent(Id, next, Trim(location, TrackingEvent.MaxLocationLength), Trim(description, TrackingEvent.MaxDescriptionLength), actor));
    }

    private void AddScan(string location, string description, EventActor? actor)
    {
        Touch();
        Events.Add(new TrackingEvent(Id, Status, Trim(location, TrackingEvent.MaxLocationLength), Trim(description, TrackingEvent.MaxDescriptionLength), actor));
    }

    private void Touch() => UpdatedUtc = DateTime.UtcNow;

    private static void Require(string location, string description)
    {
        if (string.IsNullOrWhiteSpace(location) || string.IsNullOrWhiteSpace(description)) throw new DomainValidationException("Location and description are required.");
    }

    private static string Fallback(string? value, string fallback) => string.IsNullOrWhiteSpace(value) ? fallback : value;
    private static string Trim(string value, int max) { var t = value.Trim(); return t.Length <= max ? t : t[..max]; }

    private static string? CleanNote(string? note)
    {
        if (string.IsNullOrWhiteSpace(note)) return null;
        var trimmed = note.Trim();
        if (trimmed.Length > MaxNoteLength) throw new DomainValidationException($"Notes cannot exceed {MaxNoteLength} characters.");
        return trimmed;
    }

    private static string WithNote(string text, string? note) => note is null ? text : $"{text}. {note}";

    private void Apply(ShipmentDetailsInput d)
    {
        if (string.IsNullOrWhiteSpace(d.Route.OriginCity) || string.IsNullOrWhiteSpace(d.Route.DestinationCity))
            throw new DomainValidationException("Origin and destination are required.");
        if (d.PaymentMode == PaymentMode.CashOnDelivery && d.CodAmount <= 0)
            throw new DomainValidationException("Enter the amount to collect for a cash-on-delivery shipment.");
        if (d.PaymentMode != PaymentMode.CashOnDelivery && d.CodAmount != 0)
            throw new DomainValidationException("A COD amount can only be set for cash-on-delivery shipments.");

        ShipmentType = d.ShipmentType;
        ServiceType = d.ServiceType;
        TransportMode = d.TransportMode;
        ReferenceNumber = ContactDetails.Clean(d.ReferenceNumber);
        ExpectedDeliveryDate = d.ExpectedDeliveryDate;
        Sender = d.Sender;
        Receiver = d.Receiver;
        OriginCity = d.Route.OriginCity.Trim();
        DestinationCity = d.Route.DestinationCity.Trim();
        OriginCityId = d.Route.OriginCityId;
        DestinationCityId = d.Route.DestinationCityId;
        Package = d.Package;
        PaymentMode = d.PaymentMode;
        CodAmount = d.CodAmount;
    }
}

/// <summary>
/// One entry of a shipment's history. Events are only ever added. Staff see the description; the public timeline
/// uses standard wording per status instead, so internal notes in descriptions never reach customers.
/// </summary>
public sealed class TrackingEvent
{
    public const int MaxLocationLength = 120;
    public const int MaxDescriptionLength = 350;

    private TrackingEvent() { }
    public TrackingEvent(Guid shipmentId, ShipmentStatus status, string location, string description, EventActor? actor = null)
    {
        ShipmentId = shipmentId; Status = status; Location = location; Description = description;
        RecordedByUserId = actor?.UserId; BranchId = actor?.BranchId;
    }
    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShipmentId { get; private set; }
    public ShipmentStatus Status { get; private set; }
    public string Location { get; private set; } = "";
    public string Description { get; private set; } = "";
    public DateTime OccurredUtc { get; private set; } = DateTime.UtcNow;
    /// <summary>Staff user who recorded the event; null for events recorded before Phase 6 or by the system.</summary>
    public string? RecordedByUserId { get; private set; }
    /// <summary>Branch the operator worked at when recording the event.</summary>
    public Guid? BranchId { get; private set; }
    public Shipment Shipment { get; private set; } = null!;
}
