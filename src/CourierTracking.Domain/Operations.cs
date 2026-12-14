using System.Security.Cryptography;
using System.Text;

namespace CourierTracking.Domain;

public enum PickupFailureReason { SenderUnavailable, PremisesClosed, PackageNotReady, AddressIncorrect, SenderRefused, OutOfTime, Other }

public enum DeliveryFailureReason { RecipientUnavailable, PremisesClosed, AddressIncorrect, RecipientRefused, CodNotReady, RescheduleRequested, AreaInaccessible, Other }

public enum ReturnReason { RecipientRefused, MaxAttemptsReached, AddressUnresolved, SenderRequested, Damaged, Undeliverable, Other }

public enum RecipientRelationship { Self, Family, Colleague, Neighbour, Security, Reception, Other }

public enum AttemptOutcome { Pending, Delivered, Failed }

public enum PickupOutcome { PickedUp, Failed }

/// <summary>Staff-facing wording for reason codes. Public tracking never shows these.</summary>
public static class OperationReasons
{
    public static string Text(PickupFailureReason r) => r switch
    {
        PickupFailureReason.SenderUnavailable => "sender not available",
        PickupFailureReason.PremisesClosed => "premises closed",
        PickupFailureReason.PackageNotReady => "package not ready",
        PickupFailureReason.AddressIncorrect => "address incorrect or incomplete",
        PickupFailureReason.SenderRefused => "sender refused to hand over",
        PickupFailureReason.OutOfTime => "could not reach before cut-off",
        _ => "other reason",
    };

    public static string Text(DeliveryFailureReason r) => r switch
    {
        DeliveryFailureReason.RecipientUnavailable => "recipient not available",
        DeliveryFailureReason.PremisesClosed => "premises closed",
        DeliveryFailureReason.AddressIncorrect => "address incorrect or incomplete",
        DeliveryFailureReason.RecipientRefused => "recipient refused the shipment",
        DeliveryFailureReason.CodNotReady => "cash on delivery amount not ready",
        DeliveryFailureReason.RescheduleRequested => "recipient asked for another day",
        DeliveryFailureReason.AreaInaccessible => "area not accessible",
        _ => "other reason",
    };

    public static string Text(ReturnReason r) => r switch
    {
        ReturnReason.RecipientRefused => "recipient refused",
        ReturnReason.MaxAttemptsReached => "delivery attempts exhausted",
        ReturnReason.AddressUnresolved => "address could not be resolved",
        ReturnReason.SenderRequested => "sender asked for it back",
        ReturnReason.Damaged => "damaged in transit",
        ReturnReason.Undeliverable => "undeliverable",
        _ => "other reason",
    };
}

/// <summary>One visit to collect a shipment from the sender.</summary>
public sealed class PickupAttempt
{
    private PickupAttempt() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShipmentId { get; private set; }
    public int Number { get; private set; }
    public string? StaffUserId { get; private set; }
    public DateTime AttemptedUtc { get; private set; } = DateTime.UtcNow;
    public PickupOutcome Outcome { get; private set; }
    public PickupFailureReason? FailureReason { get; private set; }
    /// <summary>Internal note. Never public.</summary>
    public string? Note { get; private set; }

    internal static PickupAttempt Succeeded(Guid shipmentId, int number, string? staffUserId) =>
        new() { ShipmentId = shipmentId, Number = number, StaffUserId = staffUserId, Outcome = PickupOutcome.PickedUp };

    internal static PickupAttempt Failed(Guid shipmentId, int number, string? staffUserId, PickupFailureReason reason, string? note) =>
        new() { ShipmentId = shipmentId, Number = number, StaffUserId = staffUserId, Outcome = PickupOutcome.Failed, FailureReason = reason, Note = note };
}

public enum OtpCheck { Verified, Incorrect, Expired, TooManyAttempts, NotIssued }

/// <summary>
/// One trip out for delivery. Optionally carries a one-time delivery code (OTP) that the recipient gives the agent.
/// Only a salted PBKDF2 hash of the code is stored; the plain code exists only while it is being sent.
/// </summary>
public sealed class DeliveryAttempt
{
    public const int OtpLength = 6;
    public const int MaxOtpSends = 5;
    public static readonly TimeSpan OtpResendInterval = TimeSpan.FromSeconds(60);
    private const int Pbkdf2Iterations = 50_000;

    private DeliveryAttempt() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ShipmentId { get; private set; }
    public int Number { get; private set; }
    public string? AgentUserId { get; private set; }
    public DateTime StartedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? CompletedUtc { get; private set; }
    public AttemptOutcome Outcome { get; private set; } = AttemptOutcome.Pending;
    public DeliveryFailureReason? FailureReason { get; private set; }
    /// <summary>Internal note. Never public.</summary>
    public string? Note { get; private set; }
    /// <summary>Date the recipient asked for the next attempt, when given.</summary>
    public DateOnly? NextAttemptDate { get; private set; }

    public string? OtpHash { get; private set; }
    public DateTime? OtpIssuedUtc { get; private set; }
    public DateTime? OtpExpiresUtc { get; private set; }
    public int OtpSendCount { get; private set; }
    public int OtpFailedChecks { get; private set; }
    public DateTime? OtpVerifiedUtc { get; private set; }

    public bool OtpIssued => OtpHash is not null;

    internal static DeliveryAttempt Start(Guid shipmentId, int number, string? agentUserId) =>
        new() { ShipmentId = shipmentId, Number = number, AgentUserId = agentUserId };

    internal void Fail(DeliveryFailureReason reason, string? note, DateOnly? nextAttemptDate)
    {
        EnsurePending();
        Outcome = AttemptOutcome.Failed;
        FailureReason = reason;
        Note = note;
        NextAttemptDate = nextAttemptDate;
        CompletedUtc = DateTime.UtcNow;
    }

    internal void Succeed()
    {
        EnsurePending();
        Outcome = AttemptOutcome.Delivered;
        CompletedUtc = DateTime.UtcNow;
    }

    /// <summary>Creates a new delivery code, replacing any earlier one, and returns it for sending. Resets failed checks.</summary>
    public string IssueOtp(DateTime nowUtc, TimeSpan validity)
    {
        EnsurePending();
        if (OtpVerifiedUtc is not null) throw new BusinessRuleException("The delivery code has already been confirmed.");
        if (OtpSendCount >= MaxOtpSends) throw new BusinessRuleException($"The delivery code has been sent {MaxOtpSends} times for this attempt. Record the attempt as failed and try again later.");
        if (OtpIssuedUtc is { } last && nowUtc - last < OtpResendInterval)
            throw new BusinessRuleException($"Wait {(int)Math.Ceiling((OtpResendInterval - (nowUtc - last)).TotalSeconds)} seconds before sending another code.");

        var code = RandomNumberGenerator.GetInt32(0, 1_000_000).ToString("D6", System.Globalization.CultureInfo.InvariantCulture);
        var salt = RandomNumberGenerator.GetBytes(16);
        OtpHash = $"v1.{Convert.ToBase64String(salt)}.{Convert.ToBase64String(Hash(code, salt))}";
        OtpIssuedUtc = nowUtc;
        OtpExpiresUtc = nowUtc + validity;
        OtpSendCount++;
        OtpFailedChecks = 0;
        return code;
    }

    /// <summary>Checks a code given by the recipient. Callers must save the attempt even when the check fails, so wrong guesses are counted.</summary>
    public OtpCheck VerifyOtp(string? code, DateTime nowUtc, int maxChecks)
    {
        if (OtpVerifiedUtc is not null) return OtpCheck.Verified;
        if (OtpHash is null) return OtpCheck.NotIssued;
        if (OtpFailedChecks >= maxChecks) return OtpCheck.TooManyAttempts;
        if (OtpExpiresUtc is { } expires && nowUtc > expires) return OtpCheck.Expired;

        var parts = OtpHash.Split('.');
        var candidate = (code ?? "").Trim();
        var matches = parts.Length == 3 && candidate.Length == OtpLength && candidate.All(char.IsAsciiDigit) &&
                      CryptographicOperations.FixedTimeEquals(Hash(candidate, Convert.FromBase64String(parts[1])), Convert.FromBase64String(parts[2]));
        if (!matches)
        {
            OtpFailedChecks++;
            return OtpFailedChecks >= maxChecks ? OtpCheck.TooManyAttempts : OtpCheck.Incorrect;
        }
        OtpVerifiedUtc = nowUtc;
        return OtpCheck.Verified;
    }

    private static byte[] Hash(string code, byte[] salt) =>
        Rfc2898DeriveBytes.Pbkdf2(Encoding.UTF8.GetBytes(code), salt, Pbkdf2Iterations, HashAlgorithmName.SHA256, 32);

    private void EnsurePending()
    {
        if (Outcome != AttemptOutcome.Pending) throw new BusinessRuleException($"Delivery attempt {Number} is already closed.");
    }
}

public enum ManifestStatus { Open, Dispatched, Closed, Cancelled }

public enum ManifestItemStatus { Loaded, Received, Missing }

/// <summary>
/// A consignment of shipments moved from one branch or hub to another. It is loaded while open, dispatched as a whole,
/// and received item by item at the destination. It closes when everything is received, or with shortages recorded.
/// The shipments' own status changes are made by the caller in the same transaction.
/// </summary>
public sealed class DispatchManifest
{
    public const int MaxItems = 500;
    public const int MaxNotesLength = 500;

    private DispatchManifest() { }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public string Number { get; private set; } = "";
    public Guid OriginBranchId { get; private set; }
    public Guid DestinationBranchId { get; private set; }
    public ManifestStatus Status { get; private set; } = ManifestStatus.Open;
    public string? VehicleNumber { get; private set; }
    public string? DriverName { get; private set; }
    /// <summary>Internal notes. Never public.</summary>
    public string? Notes { get; private set; }
    public string CreatedByUserId { get; private set; } = "";
    public DateTime CreatedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? DispatchedUtc { get; private set; }
    public string? DispatchedByUserId { get; private set; }
    public DateTime? ClosedUtc { get; private set; }
    public string? ClosedByUserId { get; private set; }
    public byte[] RowVersion { get; private set; } = [];
    public ICollection<DispatchManifestItem> Items { get; private set; } = new List<DispatchManifestItem>();

    public static DispatchManifest Create(string number, Guid originBranchId, Guid destinationBranchId, string createdByUserId,
        string? vehicleNumber, string? driverName, string? notes)
    {
        if (string.IsNullOrWhiteSpace(number)) throw new DomainValidationException("A manifest number is required.");
        if (originBranchId == destinationBranchId) throw new DomainValidationException("Choose a destination other than the origin branch.");
        if (notes?.Trim().Length > MaxNotesLength) throw new DomainValidationException($"Notes cannot exceed {MaxNotesLength} characters.");
        return new DispatchManifest
        {
            Number = number, OriginBranchId = originBranchId, DestinationBranchId = destinationBranchId, CreatedByUserId = createdByUserId,
            VehicleNumber = Clean(vehicleNumber, 20)?.ToUpperInvariant(), DriverName = Clean(driverName, 120), Notes = Clean(notes, MaxNotesLength),
        };
    }

    public void Load(Guid shipmentId)
    {
        EnsureStatus(ManifestStatus.Open, "Shipments can only be added while the manifest is open.");
        if (Items.Any(i => i.ShipmentId == shipmentId)) throw new BusinessRuleException("The shipment is already on this manifest.");
        if (Items.Count >= MaxItems) throw new BusinessRuleException($"A manifest can hold at most {MaxItems} shipments. Start another manifest.");
        Items.Add(new DispatchManifestItem(Id, shipmentId));
    }

    /// <summary>Removes a shipment while the manifest is open and returns the removed item.</summary>
    public DispatchManifestItem Unload(Guid shipmentId)
    {
        EnsureStatus(ManifestStatus.Open, "Shipments can only be removed while the manifest is open.");
        var item = Items.FirstOrDefault(i => i.ShipmentId == shipmentId) ?? throw new BusinessRuleException("The shipment is not on this manifest.");
        Items.Remove(item);
        return item;
    }

    public void MarkDispatched(string userId)
    {
        EnsureStatus(ManifestStatus.Open, "Only an open manifest can be dispatched.");
        if (Items.Count == 0) throw new BusinessRuleException("Add at least one shipment before dispatching the manifest.");
        Status = ManifestStatus.Dispatched;
        DispatchedUtc = DateTime.UtcNow;
        DispatchedByUserId = userId;
    }

    /// <summary>Marks one shipment as received. Returns true when that completed the manifest (it is then closed).</summary>
    public bool Receive(Guid shipmentId, string userId)
    {
        EnsureStatus(ManifestStatus.Dispatched, "Shipments can only be received after the manifest has been dispatched.");
        var item = Items.FirstOrDefault(i => i.ShipmentId == shipmentId) ?? throw new BusinessRuleException("This shipment is not on the manifest.");
        if (item.Status != ManifestItemStatus.Loaded) throw new BusinessRuleException("This shipment has already been received.");
        item.MarkReceived(userId);
        if (Items.All(i => i.Status != ManifestItemStatus.Loaded))
        {
            Status = ManifestStatus.Closed;
            ClosedUtc = DateTime.UtcNow;
            ClosedByUserId = userId;
            return true;
        }
        return false;
    }

    /// <summary>Closes a dispatched manifest. Unreceived items are recorded as missing only when <paramref name="acceptShortages"/> is set.</summary>
    public IReadOnlyList<Guid> Close(bool acceptShortages, string userId)
    {
        EnsureStatus(ManifestStatus.Dispatched, "Only a dispatched manifest can be closed.");
        var outstanding = Items.Where(i => i.Status == ManifestItemStatus.Loaded).ToList();
        if (outstanding.Count > 0 && !acceptShortages)
            throw new BusinessRuleException($"{outstanding.Count} shipment(s) have not been received. Receive them, or close the manifest recording them as missing.");
        foreach (var item in outstanding) item.MarkMissing();
        Status = ManifestStatus.Closed;
        ClosedUtc = DateTime.UtcNow;
        ClosedByUserId = userId;
        return outstanding.Select(i => i.ShipmentId).ToList();
    }

    public void Cancel(string userId)
    {
        EnsureStatus(ManifestStatus.Open, "Only an open manifest can be cancelled. A dispatched manifest must be received or closed.");
        Items.Clear();
        Status = ManifestStatus.Cancelled;
        ClosedUtc = DateTime.UtcNow;
        ClosedByUserId = userId;
    }

    private void EnsureStatus(ManifestStatus expected, string message)
    {
        if (Status != expected) throw new BusinessRuleException(message);
    }

    private static string? Clean(string? value, int max)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > max) throw new DomainValidationException($"Keep this under {max} characters.");
        return trimmed;
    }
}

public sealed class DispatchManifestItem
{
    private DispatchManifestItem() { }
    internal DispatchManifestItem(Guid manifestId, Guid shipmentId) { ManifestId = manifestId; ShipmentId = shipmentId; }

    public Guid Id { get; private set; } = Guid.NewGuid();
    public Guid ManifestId { get; private set; }
    public Guid ShipmentId { get; private set; }
    public ManifestItemStatus Status { get; private set; } = ManifestItemStatus.Loaded;
    public DateTime LoadedUtc { get; private set; } = DateTime.UtcNow;
    public DateTime? ReceivedUtc { get; private set; }
    public string? ReceivedByUserId { get; private set; }

    internal void MarkReceived(string userId) { Status = ManifestItemStatus.Received; ReceivedUtc = DateTime.UtcNow; ReceivedByUserId = userId; }
    internal void MarkMissing() => Status = ManifestItemStatus.Missing;
}
