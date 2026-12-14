using CourierTracking.Domain;
using static CourierTracking.Domain.ShipmentStatus;

namespace CourierTracking.UnitTests.Shipments;

/// <summary>Phase 6 shipment operations: pickup, network movement, delivery attempts, exceptions and returns.</summary>
public sealed class DeliveryOperationsTests
{
    private static readonly Guid DeliveryBranch = Guid.NewGuid();
    private static readonly EventActor Agent = new("agent-1", DeliveryBranch);

    private static Shipment AtDeliveryBranch(PaymentMode payment = PaymentMode.Prepaid, decimal cod = 0m)
    {
        var s = Shipment.Book("CRX2026000101", TestData.Input(payment, cod), Guid.NewGuid(), "user-1");
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        s.Dispatch("Gurugram", "Dispatched");
        s.ArriveAt(DeliveryBranch, isDeliveryBranch: true, "Jaipur");
        return s;
    }

    private static Shipment SentOut()
    {
        var s = AtDeliveryBranch();
        s.StartDeliveryAttempt("agent-1", "Jaipur", "Out for delivery", maxAttempts: 3, Agent);
        return s;
    }

    // ------------------------------------------------------------------ pickup

    [Fact]
    public void Scheduling_a_pickup_adds_one_public_event_and_rescheduling_adds_none()
    {
        var s = TestData.Booked();
        Assert.True(s.SchedulePickup("Gurugram"));
        Assert.False(s.SchedulePickup("Gurugram"));
        Assert.Equal(PickupScheduled, s.Status);
        Assert.Single(s.Events, e => e.Status == PickupScheduled);
    }

    [Fact]
    public void Failed_pickup_records_the_attempt_and_can_be_rescheduled_then_collected()
    {
        var s = TestData.Booked();
        s.SchedulePickup("Gurugram");
        s.RecordPickupFailure(PickupFailureReason.PremisesClosed, "Gurugram", "Shutter down at 11:00", "staff-1");

        Assert.Equal(PickupFailed, s.Status);
        var attempt = Assert.Single(s.PickupAttempts);
        Assert.Equal(PickupOutcome.Failed, attempt.Outcome);
        Assert.Equal("Shutter down at 11:00", attempt.Note);

        Assert.True(s.SchedulePickup("Gurugram"));
        Assert.True(s.ConfirmPickup("Gurugram", "Picked up", "staff-1"));
        Assert.Equal(2, s.PickupAttempts.Count);
        Assert.Equal(PickedUp, s.Status);
    }

    [Fact]
    public void Confirming_pickup_twice_is_harmless()
    {
        var s = TestData.Booked();
        Assert.True(s.ConfirmPickup("Gurugram", "Picked up", "staff-1"));
        Assert.False(s.ConfirmPickup("Gurugram", "Picked up", "staff-1"));
        Assert.Single(s.Events, e => e.Status == PickedUp);
    }

    [Fact]
    public void Pickup_failure_after_collection_is_rejected()
    {
        var s = TestData.Booked();
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        Assert.Throws<BusinessRuleException>(() => s.RecordPickupFailure(PickupFailureReason.Other, "Gurugram", null, "staff-1"));
    }

    [Theory]
    [InlineData(PickupScheduled)]
    [InlineData(OutForDelivery)]
    [InlineData(Delivered)]
    [InlineData(DeliveryFailed)]
    [InlineData(OnHold)]
    [InlineData(ReturnInitiated)]
    public void Statuses_with_their_own_rules_cannot_be_set_by_a_plain_status_change(ShipmentStatus target)
    {
        var s = AtDeliveryBranch();
        Assert.Throws<BusinessRuleException>(() => s.Advance(target, "Jaipur", "Forced"));
    }

    // ------------------------------------------------------------------ network movement

    [Fact]
    public void Hub_arrival_keeps_the_shipment_in_transit_and_moves_custody()
    {
        var origin = Guid.NewGuid();
        var hub = Guid.NewGuid();
        var s = Shipment.Book("CRX2026000102", TestData.Input(), origin, "user-1");
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        s.ReceiveAtOrigin("Gurugram");
        s.Dispatch("Gurugram", "Dispatched");

        s.ArriveAt(hub, isDeliveryBranch: false, "Jaipur Hub");
        Assert.Equal(InTransit, s.Status);
        Assert.Equal(hub, s.HandlingBranchId);
        Assert.Equal(origin, s.BranchId);
        Assert.Contains(s.Events, e => e.Description == "Received at hub" && e.Status == InTransit);

        s.Dispatch("Jaipur Hub", "Departed hub");
        s.ArriveAt(DeliveryBranch, isDeliveryBranch: true, "Churu");
        Assert.Equal(ArrivedAtDestination, s.Status);
        Assert.Equal(DeliveryBranch, s.HandlingBranchId);
    }

    [Fact]
    public void Receive_at_origin_requires_a_picked_up_shipment()
    {
        Assert.Throws<BusinessRuleException>(() => TestData.Booked().ReceiveAtOrigin("Gurugram"));
    }

    [Fact]
    public void Booked_shipment_cannot_be_dispatched()
    {
        Assert.Throws<BusinessRuleException>(() => TestData.Booked().Dispatch("Gurugram", "Dispatched"));
    }

    // ------------------------------------------------------------------ delivery attempts

    [Fact]
    public void Starting_delivery_opens_a_numbered_attempt_for_the_agent()
    {
        var s = SentOut();
        Assert.Equal(ShipmentStatus.OutForDelivery, s.Status);
        var attempt = Assert.IsType<DeliveryAttempt>(s.OpenAttempt);
        Assert.Equal(1, attempt.Number);
        Assert.Equal("agent-1", attempt.AgentUserId);
        Assert.Equal("agent-1", s.Events.Last().RecordedByUserId);
        Assert.Equal(DeliveryBranch, s.Events.Last().BranchId);
    }

    [Fact]
    public void Delivery_cannot_start_before_arrival()
    {
        var s = TestData.Booked();
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        Assert.Throws<BusinessRuleException>(() => s.StartDeliveryAttempt("agent-1", "Gurugram", "Out", 3));
    }

    [Fact]
    public void Failed_attempt_keeps_the_reason_internally_and_the_requested_date()
    {
        var s = SentOut();
        s.RecordDeliveryFailure(DeliveryFailureReason.RescheduleRequested, "Jaipur", "Call before 10am", new DateOnly(2026, 12, 20), Agent);

        Assert.Equal(DeliveryFailed, s.Status);
        Assert.Null(s.OpenAttempt);
        var attempt = Assert.Single(s.DeliveryAttempts);
        Assert.Equal(AttemptOutcome.Failed, attempt.Outcome);
        Assert.Equal(DeliveryFailureReason.RescheduleRequested, attempt.FailureReason);
        Assert.Equal(new DateOnly(2026, 12, 20), attempt.NextAttemptDate);
        Assert.Equal(1, s.FailedDeliveryAttempts);
    }

    [Fact]
    public void Attempts_stop_at_the_configured_maximum_and_a_return_can_then_start()
    {
        var s = AtDeliveryBranch();
        for (var i = 0; i < 2; i++)
        {
            s.StartDeliveryAttempt("agent-1", "Jaipur", "Out for delivery", 2);
            s.RecordDeliveryFailure(DeliveryFailureReason.RecipientUnavailable, "Jaipur", null, null);
        }

        var ex = Assert.Throws<BusinessRuleException>(() => s.StartDeliveryAttempt("agent-1", "Jaipur", "Out for delivery", 2));
        Assert.Contains("maximum of 2", ex.Message);

        s.InitiateReturn(ReturnReason.MaxAttemptsReached, "Jaipur", null);
        Assert.Equal(ReturnInitiated, s.Status);
        Assert.Equal(ReturnReason.MaxAttemptsReached, s.ReturnReason);
    }

    [Fact]
    public void Delivering_closes_the_attempt()
    {
        var s = SentOut();
        s.Deliver("Vikram Singh", otpRequired: false, Agent);

        Assert.Equal(Delivered, s.Status);
        Assert.NotNull(s.DeliveredUtc);
        Assert.Equal(AttemptOutcome.Delivered, Assert.Single(s.DeliveryAttempts).Outcome);
        Assert.Throws<BusinessRuleException>(() => s.Deliver("Vikram Singh", false));
    }

    [Fact]
    public void Delivery_that_requires_a_code_is_refused_until_the_code_is_verified()
    {
        var s = SentOut();
        var now = DateTime.UtcNow;
        var code = s.OpenAttempt!.IssueOtp(now, TimeSpan.FromHours(1));

        Assert.Throws<BusinessRuleException>(() => s.Deliver("Vikram Singh", otpRequired: true));
        Assert.Equal(OtpCheck.Verified, s.OpenAttempt!.VerifyOtp(code, now, 5));
        s.Deliver("Vikram Singh", otpRequired: true);
        Assert.Equal(Delivered, s.Status);
    }

    [Fact]
    public void Shipments_sent_out_before_attempts_existed_get_one_adopted()
    {
        // Phase 5 data: out for delivery with no attempt row.
        var s = AtDeliveryBranch();
        s.StartDeliveryAttempt("agent-1", "Jaipur", "Out", 3);
        s.DeliveryAttempts.Clear(); // simulate a legacy row without attempts

        var adopted = s.CurrentDeliveryAttempt("agent-1");
        Assert.Equal(AttemptOutcome.Pending, adopted.Outcome);
        Assert.Same(adopted, s.CurrentDeliveryAttempt("agent-1"));
    }

    [Fact]
    public void Recipient_name_is_required_and_bounded()
    {
        var s = SentOut();
        Assert.Throws<DomainValidationException>(() => s.Deliver(" ", false));
        Assert.Throws<DomainValidationException>(() => s.Deliver(new string('a', Shipment.MaxPersonNameLength + 1), false));
    }

    // ------------------------------------------------------------------ exceptions (holds)

    [Fact]
    public void Hold_remembers_the_status_and_resume_restores_it()
    {
        var s = AtDeliveryBranch();
        s.PlaceOnHold(AddressIssue, "Jaipur", "Flat number missing");
        Assert.Equal(AddressIssue, s.Status);
        Assert.Equal(ArrivedAtDestination, s.HeldFromStatus);

        s.PlaceOnHold(Damaged, "Jaipur", "Box crushed"); // switching exception keeps the original status
        Assert.Equal(ArrivedAtDestination, s.HeldFromStatus);

        s.ResumeFromHold("Jaipur", "Customer confirmed address");
        Assert.Equal(ArrivedAtDestination, s.Status);
        Assert.Null(s.HeldFromStatus);
    }

    [Fact]
    public void Hold_is_refused_while_out_for_delivery_and_for_terminal_shipments()
    {
        Assert.Throws<BusinessRuleException>(() => SentOut().PlaceOnHold(OnHold, "Jaipur", "Paused"));

        var delivered = SentOut();
        delivered.Deliver("Vikram Singh", false);
        Assert.Throws<BusinessRuleException>(() => delivered.PlaceOnHold(OnHold, "Jaipur", "Paused"));
    }

    [Theory]
    [InlineData(InTransit)]
    [InlineData(Delivered)]
    public void Only_hold_statuses_are_accepted_as_exceptions(ShipmentStatus status)
    {
        Assert.Throws<DomainValidationException>(() => AtDeliveryBranch().PlaceOnHold(status, "Jaipur", "x"));
    }

    [Fact]
    public void Hold_requires_a_reason()
    {
        Assert.Throws<DomainValidationException>(() => AtDeliveryBranch().PlaceOnHold(OnHold, "Jaipur", " "));
    }

    [Fact]
    public void Resume_without_an_open_exception_is_rejected()
    {
        Assert.Throws<BusinessRuleException>(() => AtDeliveryBranch().ResumeFromHold("Jaipur", null));
    }

    [Fact]
    public void Arrival_during_an_exception_moves_custody_but_keeps_the_exception()
    {
        var s = TestData.Booked();
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        s.Dispatch("Gurugram", "Dispatched");
        s.PlaceOnHold(Lost, "Gurugram", "Missing from manifest");

        s.ArriveDuringException(DeliveryBranch, "Jaipur");
        Assert.Equal(Lost, s.Status);
        Assert.Equal(DeliveryBranch, s.HandlingBranchId);
        Assert.Throws<BusinessRuleException>(() => AtDeliveryBranch().ArriveDuringException(DeliveryBranch, "Jaipur"));
    }

    // ------------------------------------------------------------------ returns

    [Fact]
    public void Return_cannot_start_before_pickup_or_while_out_for_delivery()
    {
        var booked = Assert.Throws<BusinessRuleException>(() => TestData.Booked().InitiateReturn(ReturnReason.SenderRequested, "Gurugram", null));
        Assert.Contains("Cancel the booking", booked.Message);
        Assert.Throws<BusinessRuleException>(() => SentOut().InitiateReturn(ReturnReason.SenderRequested, "Jaipur", null));
    }

    [Fact]
    public void Return_can_start_from_an_exception_and_clears_it()
    {
        var s = AtDeliveryBranch();
        s.PlaceOnHold(Damaged, "Jaipur", "Leaking");
        s.InitiateReturn(ReturnReason.Damaged, "Jaipur", "Sender informed");
        Assert.Equal(ReturnInitiated, s.Status);
        Assert.Null(s.HeldFromStatus);
    }

    [Fact]
    public void Return_completes_only_back_at_the_booking_branch()
    {
        var origin = Guid.NewGuid();
        var s = Shipment.Book("CRX2026000103", TestData.Input(), origin, "user-1");
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        s.Dispatch("Gurugram", "Dispatched");
        s.ArriveAt(DeliveryBranch, true, "Jaipur");
        s.InitiateReturn(ReturnReason.RecipientRefused, "Jaipur", null);

        Assert.Throws<BusinessRuleException>(() => s.CompleteReturn("Asha Rao", "Jaipur"));

        s.Dispatch("Jaipur", "Return dispatched");
        Assert.Equal(ReturnInitiated, s.Status);
        s.ArriveAt(origin, isDeliveryBranch: false, "Gurugram");
        Assert.Contains(s.Events, e => e.Description == "Return arrived at origin branch");

        s.CompleteReturn("Asha Rao", "Gurugram");
        Assert.Equal(Returned, s.Status);
        Assert.Equal("Asha Rao", s.ReturnReceivedBy);
        Assert.NotNull(s.ReturnedUtc);
    }

    [Fact]
    public void Lifecycle_describes_statuses_in_plain_words()
    {
        Assert.Equal("picked up", ShipmentLifecycle.Describe(PickedUp));
        Assert.All(Enum.GetValues<ShipmentStatus>(), st => Assert.False(string.IsNullOrWhiteSpace(ShipmentLifecycle.Describe(st))));
    }
}
