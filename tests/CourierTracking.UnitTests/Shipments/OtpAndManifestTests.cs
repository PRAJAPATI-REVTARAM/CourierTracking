using CourierTracking.Domain;

namespace CourierTracking.UnitTests.Shipments;

public sealed class DeliveryOtpTests
{
    private static readonly DateTime Now = new(2026, 12, 12, 9, 0, 0, DateTimeKind.Utc);

    private static DeliveryAttempt Attempt()
    {
        var s = Shipment.Book("CRX2026000201", TestData.Input(), Guid.NewGuid(), "user-1");
        s.ConfirmPickup("Gurugram", "Picked up", "staff-1");
        s.Dispatch("Gurugram", "Dispatched");
        s.ArriveAt(Guid.NewGuid(), true, "Jaipur");
        return s.StartDeliveryAttempt("agent-1", "Jaipur", "Out for delivery", 3);
    }

    private static string Wrong(string code) => code == "000000" ? "111111" : "000000";

    [Fact]
    public void Issued_code_is_six_digits_and_only_a_salted_hash_is_stored()
    {
        var a = Attempt();
        var code = a.IssueOtp(Now, TimeSpan.FromHours(24));

        Assert.Matches("^[0-9]{6}$", code);
        Assert.StartsWith("v1.", a.OtpHash);
        Assert.DoesNotContain(code, a.OtpHash);
        Assert.Equal(Now.AddHours(24), a.OtpExpiresUtc);
        Assert.Equal(1, a.OtpSendCount);
    }

    [Fact]
    public void Correct_code_verifies_and_stays_verified()
    {
        var a = Attempt();
        var code = a.IssueOtp(Now, TimeSpan.FromHours(1));
        Assert.Equal(OtpCheck.Verified, a.VerifyOtp($" {code} ", Now.AddMinutes(5), 5));
        Assert.Equal(OtpCheck.Verified, a.VerifyOtp("garbage", Now.AddMinutes(6), 5));
        Assert.Equal(Now.AddMinutes(5), a.OtpVerifiedUtc);
    }

    [Fact]
    public void Wrong_codes_are_counted_and_lock_the_code_at_the_limit()
    {
        var a = Attempt();
        var code = a.IssueOtp(Now, TimeSpan.FromHours(1));

        Assert.Equal(OtpCheck.Incorrect, a.VerifyOtp(Wrong(code), Now, 3));
        Assert.Equal(OtpCheck.Incorrect, a.VerifyOtp("12ab56", Now, 3));
        Assert.Equal(OtpCheck.TooManyAttempts, a.VerifyOtp("", Now, 3));
        Assert.Equal(3, a.OtpFailedChecks);
        // Even the right code is refused once locked.
        Assert.Equal(OtpCheck.TooManyAttempts, a.VerifyOtp(code, Now, 3));
    }

    [Fact]
    public void Expired_code_is_refused()
    {
        var a = Attempt();
        var code = a.IssueOtp(Now, TimeSpan.FromMinutes(30));
        Assert.Equal(OtpCheck.Expired, a.VerifyOtp(code, Now.AddMinutes(31), 5));
    }

    [Fact]
    public void Verify_without_a_code_reports_not_issued()
    {
        Assert.Equal(OtpCheck.NotIssued, Attempt().VerifyOtp("123456", Now, 5));
    }

    [Fact]
    public void Resend_waits_for_the_interval_replaces_the_code_and_resets_wrong_guesses()
    {
        var a = Attempt();
        var first = a.IssueOtp(Now, TimeSpan.FromHours(1));
        a.VerifyOtp(Wrong(first), Now, 5);

        var ex = Assert.Throws<BusinessRuleException>(() => a.IssueOtp(Now.AddSeconds(10), TimeSpan.FromHours(1)));
        Assert.Contains("50 seconds", ex.Message);

        var oldHash = a.OtpHash;
        var second = a.IssueOtp(Now.AddSeconds(61), TimeSpan.FromHours(1));
        Assert.NotEqual(oldHash, a.OtpHash);
        Assert.Equal(0, a.OtpFailedChecks);
        Assert.Equal(OtpCheck.Verified, a.VerifyOtp(second, Now.AddSeconds(62), 5));
    }

    [Fact]
    public void Sends_are_limited_per_attempt()
    {
        var a = Attempt();
        for (var i = 0; i < DeliveryAttempt.MaxOtpSends; i++) a.IssueOtp(Now.AddMinutes(2 * i), TimeSpan.FromHours(1));
        Assert.Throws<BusinessRuleException>(() => a.IssueOtp(Now.AddHours(1), TimeSpan.FromHours(1)));
    }
}

public sealed class DispatchManifestTests
{
    private static readonly Guid Origin = Guid.NewGuid(), Destination = Guid.NewGuid();

    private static DispatchManifest Manifest() => DispatchManifest.Create("MF-20261212-001", Origin, Destination, "manager-1", " hr26 ab 1234 ", "Ravi", null);

    [Fact]
    public void Create_normalises_the_vehicle_and_refuses_the_same_branch()
    {
        Assert.Equal("HR26 AB 1234", Manifest().VehicleNumber);
        Assert.Throws<DomainValidationException>(() => DispatchManifest.Create("MF-1", Origin, Origin, "m", null, null, null));
    }

    [Fact]
    public void Load_and_unload_only_while_open_and_without_duplicates()
    {
        var m = Manifest();
        var a = Guid.NewGuid();
        m.Load(a);
        Assert.Throws<BusinessRuleException>(() => m.Load(a));
        m.Unload(a);
        Assert.Empty(m.Items);
        Assert.Throws<BusinessRuleException>(() => m.Unload(a));

        m.Load(a);
        m.MarkDispatched("manager-1");
        Assert.Throws<BusinessRuleException>(() => m.Load(Guid.NewGuid()));
        Assert.Throws<BusinessRuleException>(() => m.Unload(a));
    }

    [Fact]
    public void Empty_manifest_cannot_be_dispatched()
    {
        Assert.Throws<BusinessRuleException>(() => Manifest().MarkDispatched("manager-1"));
    }

    [Fact]
    public void Receiving_every_item_closes_the_manifest()
    {
        var m = Manifest();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        m.Load(a); m.Load(b);
        Assert.Throws<BusinessRuleException>(() => m.Receive(a, "hub-1")); // not dispatched yet
        m.MarkDispatched("manager-1");

        Assert.False(m.Receive(a, "hub-1"));
        Assert.Throws<BusinessRuleException>(() => m.Receive(a, "hub-1"));
        Assert.Throws<BusinessRuleException>(() => m.Receive(Guid.NewGuid(), "hub-1"));
        Assert.True(m.Receive(b, "hub-1"));
        Assert.Equal(ManifestStatus.Closed, m.Status);
        Assert.All(m.Items, i => Assert.Equal(ManifestItemStatus.Received, i.Status));
    }

    [Fact]
    public void Closing_with_shortages_needs_confirmation_and_returns_the_missing_shipments()
    {
        var m = Manifest();
        Guid a = Guid.NewGuid(), b = Guid.NewGuid();
        m.Load(a); m.Load(b);
        m.MarkDispatched("manager-1");
        m.Receive(a, "hub-1");

        Assert.Throws<BusinessRuleException>(() => m.Close(acceptShortages: false, "hub-1"));
        var missing = m.Close(acceptShortages: true, "hub-1");

        Assert.Equal([b], missing);
        Assert.Equal(ManifestStatus.Closed, m.Status);
        Assert.Equal(ManifestItemStatus.Missing, m.Items.Single(i => i.ShipmentId == b).Status);
    }

    [Fact]
    public void Only_an_open_manifest_can_be_cancelled()
    {
        var open = Manifest();
        open.Load(Guid.NewGuid());
        open.Cancel("manager-1");
        Assert.Equal(ManifestStatus.Cancelled, open.Status);
        Assert.Empty(open.Items);

        var dispatched = Manifest();
        dispatched.Load(Guid.NewGuid());
        dispatched.MarkDispatched("manager-1");
        Assert.Throws<BusinessRuleException>(() => dispatched.Cancel("manager-1"));
    }
}
