using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;
using Microsoft.AspNetCore.Components.Forms;
using Microsoft.JSInterop;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class ManageShipment
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;
    [Inject] private IJSRuntime JS { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    [SupplyParameterFromQuery(Name = "created")] public int? CreatedFlag { get; set; }

    private ShipmentDetailsDto? s;
    private ShipmentOperationsDto? ops;
    private ProofOfDeliveryDto? pod;
    private ApiProblem? loadProblem, actionProblem, cancelProblem, podProblem, dialogProblem;
    private List<BranchDto> branches = [];
    private List<StaffDto> pickupStaff = [], deliveryAgents = [];
    private string selectedBranchId = "", pickupStaffId = "", deliveryAgentId = "", description = "", cancelReason = "";
    private string recipientName = "", relationship = "Self", deliveryNotes = "", otp = "";
    private string dialogReason = "", dialogText = "";
    private DateOnly? dialogDate;
    private Guid? scanCityId, myBranchId;
    private DateTime? pickupSchedule;
    private bool busy, uploading, cancelOpen, isAdmin, isManager, isStaff, isAgent, createdShown, codCollected, padReady;
    private string userId = "";
    private DialogState dialog = new();

    private bool Created => CreatedFlag == 1 && !createdShown;
    private bool CanManage => isAdmin || isManager;
    private bool canBook => isAdmin || isManager || isStaff;
    private bool Terminal => s is not null && PortalText.IsTerminal(s.Status);
    private bool BeforePickup => s?.Status is "Booked" or "PickupScheduled" or "PickupFailed";
    /// <summary>Operations follow custody: managers act only on shipments their branch holds (the API enforces this).</summary>
    private bool AtMyBranch => isAdmin || (ops?.HandlingBranchId is { } h && h == myBranchId) || (ops?.HandlingBranchId is null && s?.BranchId is null);
    private bool Manages => CanManage && AtMyBranch;
    private bool IsPickupStaff => isStaff && s?.Assignment?.PickupStaffId == userId;
    private bool IsAssignedAgent => isAgent && s?.Assignment?.DeliveryAgentId == userId;
    private bool OnActiveManifest => ops?.Manifests.Any(m => m.ItemStatus == "Loaded" && m.Status is "Open" or "Dispatched") == true;
    private bool PodOpen => s?.Status == "OutForDelivery" && (Manages || IsAssignedAgent);
    private bool AttemptsExhausted => ops is not null && ops.DeliveryAttempts.Count(a => a.Outcome == "Failed") >= ops.MaxDeliveryAttempts;
    private bool ShowsScanControls => Actions.Any(a => a.UsesScan);
    private IEnumerable<ShipmentEventDto> History => ops?.History.OrderByDescending(x => x.OccurredUtc)
        ?? s!.Events.OrderByDescending(x => x.OccurredUtc).Select(e => new ShipmentEventDto(e.Status, e.Location, e.Description, e.OccurredUtc, null, null));
    private List<PodFileDto> StagedPhotos => ops?.PodFiles.Where(f => !f.Attached && f.Kind == PodFileKinds.Photo).OrderBy(f => f.UploadedUtc).ToList() ?? [];
    private PodFileDto? StagedSignature => ops?.PodFiles.Where(f => !f.Attached && f.Kind == PodFileKinds.Signature).OrderByDescending(f => f.UploadedUtc).FirstOrDefault();
    private List<PodFileDto> AttachedFiles => ops?.PodFiles.Where(f => f.Attached).OrderBy(f => f.Kind == PodFileKinds.Photo).ToList() ?? [];

    private string NextStepHint => s?.Status switch
    {
        _ when OnActiveManifest && !PortalText.IsHold(s!.Status) => "Loaded for another branch. Custody changes when the destination scans it in.",
        "Booked" or "PickupScheduled" or "PickupFailed" => "Collect the shipment from the sender.",
        "PickedUp" or "ReceivedAtOrigin" => "Scan it in at the hub, send it to another branch on a manifest, or dispatch it for local delivery.",
        "InTransit" or "ArrivedAtDestination" => "Send it out with a delivery agent.",
        "OutForDelivery" => "The agent records the outcome below.",
        "DeliveryFailed" => AttemptsExhausted ? "All delivery attempts are used. Return it to the sender." : "Retry delivery, or return it to the sender.",
        "ReturnInitiated" => "Bring it back to the booking branch and hand it to the sender.",
        _ when s is not null && PortalText.IsHold(s.Status) => "Resolve the exception to continue, or return the shipment.",
        _ => "",
    };

    private string? ManifestHint => s?.Status switch
    {
        _ when OnActiveManifest => "This shipment is on a manifest. It moves when the manifest is dispatched and received.",
        "PickedUp" or "ReceivedAtOrigin" when CanManage => "To send it to another branch or hub, load it onto a dispatch manifest.",
        "ReturnInitiated" when ops is not null && ops.HandlingBranchId != s.BranchId => "Send it back to the booking branch on a manifest.",
        _ => null,
    };

    /// <summary>Why the next step cannot be recorded yet (the API enforces the same rules).</summary>
    private string? BlockedReason => s?.Status switch
    {
        "Booked" or "PickupScheduled" or "PickupFailed" when s.BranchId is null => "Assign the shipment to a branch first.",
        "Booked" or "PickupScheduled" or "PickupFailed" when s.Assignment?.PickupStaffId is null => "Assign pickup staff below before recording pickup.",
        "InTransit" or "ArrivedAtDestination" or "DeliveryFailed" when s.Assignment?.DeliveryAgentId is null => "Assign a delivery agent below first.",
        _ => null,
    };

    private sealed record ShipmentAction(string Label, Func<Task> Run, bool Primary = false, bool Danger = false, bool UsesScan = false, bool NeedsAssignee = false);

    /// <summary>The buttons offered for the current status and role. The API enforces the same rules and custody.</summary>
    private List<ShipmentAction> Actions
    {
        get
        {
            var list = new List<ShipmentAction>();
            if (s is null || ops is null || Terminal) return list;
            var status = s.Status;
            if (OnActiveManifest)
            {
                if (Manages && status != "Lost") list.Add(new("Report missing", () => OpenHold("Lost")));
                return list;
            }
            switch (status)
            {
                case "Booked" or "PickupScheduled" or "PickupFailed" when Manages || IsPickupStaff:
                    list.Add(new("Confirm pickup", RecordPickup, Primary: true, UsesScan: true, NeedsAssignee: true));
                    if (status != "PickupFailed") list.Add(new("Pickup failed", OpenPickupFailure, NeedsAssignee: true));
                    break;
                case "PickedUp" when Manages:
                    list.Add(new("Receive at origin hub", ReceiveAtHub, Primary: true, UsesScan: true));
                    list.Add(new("Dispatch for local delivery", RecordDispatch, UsesScan: true));
                    break;
                case "ReceivedAtOrigin" when Manages:
                    list.Add(new("Dispatch for local delivery", RecordDispatch, Primary: true, UsesScan: true));
                    break;
                case "InTransit" or "ArrivedAtDestination" when Manages || IsAssignedAgent:
                    list.Add(new("Send out for delivery", MarkOutForDelivery, Primary: true, UsesScan: true, NeedsAssignee: true));
                    break;
                case "DeliveryFailed" when (Manages || IsAssignedAgent) && !AttemptsExhausted:
                    list.Add(new("Retry delivery", RetryDelivery, Primary: true, UsesScan: true, NeedsAssignee: true));
                    break;
                case "ReturnInitiated" when Manages && ops.HandlingBranchId == s.BranchId:
                    list.Add(new("Hand back to sender", OpenCompleteReturn, Primary: true));
                    break;
            }
            if (!Manages) return list;
            if (PortalText.IsHold(status))
            {
                list.Add(new("Resolve exception", OpenResume, Primary: list.Count == 0));
                list.Add(new("Change exception", () => OpenHold(null)));
            }
            else if (status is not ("OutForDelivery" or "ReturnInitiated"))
            {
                list.Add(new("Raise exception", () => OpenHold(null)));
            }
            if (status is "PickedUp" or "ReceivedAtOrigin" or "InTransit" or "ArrivedAtDestination" or "DeliveryFailed" || (PortalText.IsHold(status) && ops.HeldFromStatus is not ("Booked" or "PickupScheduled" or "PickupFailed")))
                list.Add(new("Return to sender", OpenReturn, Danger: true));
            return list;
        }
    }

    protected override async Task OnParametersSetAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        isManager = user.IsInRole("BranchManager");
        isStaff = user.IsInRole("Staff");
        isAgent = user.IsInRole("DeliveryAgent");
        userId = PortalClaims.UserId(user);
        if (CanManage)
        {
            try
            {
                branches = await Api.GetBranchesAsync();
                if (!isAdmin) myBranchId = branches.FirstOrDefault()?.Id;
            }
            catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
        }
        await ReloadAsync();
    }

    protected override async Task OnAfterRenderAsync(bool firstRender)
    {
        if (PodOpen && !padReady)
        {
            padReady = true;
            await JS.InvokeVoidAsync("ctPortal.signature.init", "sigpad");
        }
        else if (!PodOpen) padReady = false;
    }

    private async Task ReloadAsync()
    {
        try
        {
            s = await Api.GetShipmentAsync(Id);
            loadProblem = null;
        }
        catch (Exception ex)
        {
            loadProblem = ApiProblem.From(ex);
            s = null;
            return;
        }
        ops = s.Operations;
        pod = s.ProofOfDelivery;
        selectedBranchId = s.BranchId?.ToString() ?? "";
        pickupStaffId = s.Assignment?.PickupStaffId ?? "";
        deliveryAgentId = s.Assignment?.DeliveryAgentId ?? "";
        pickupSchedule = s.Assignment?.PickupScheduledUtc is { } ps ? Time.ToLocal(ps) : null;
        if (recipientName.Length == 0) recipientName = s.Receiver.Name;
        pickupStaff = deliveryAgents = [];
        if (Manages && !Terminal)
        {
            try
            {
                // Pickup staff come from the booking branch; delivery agents from the branch holding the shipment.
                if (s.BranchId is { } booking && BeforePickup)
                    pickupStaff = (await Api.GetAssignmentOptionsAsync(booking)).Where(x => x.Roles.Contains("Staff") || x.Roles.Contains("BranchManager")).ToList();
                if ((ops?.HandlingBranchId ?? s.BranchId) is { } holding)
                    deliveryAgents = (await Api.GetAssignmentOptionsAsync(holding)).Where(x => x.Roles.Contains("DeliveryAgent")).ToList();
            }
            catch (Exception ex) { actionProblem = ApiProblem.From(ex); }
        }
        await LoadBillingAsync();
    }

    private async Task Run(Func<Task> action, string success)
    {
        if (busy) return;
        busy = true;
        actionProblem = null;
        createdShown = true;
        try
        {
            await action();
            Toasts.Success(success);
            description = "";
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            actionProblem = ApiProblem.From(ex);
            await ReloadAsync();
        }
        finally { busy = false; }
    }

    /// <summary>The chosen scan city, or empty so the API uses the city of the branch holding the shipment.</summary>
    private async Task<string> ScanLocation()
    {
        if (scanCityId is not Guid cityId) return "";
        var city = (await Api.GetCitiesAsync()).SingleOrDefault(x => x.Id == cityId);
        return city is null ? "" : $"{city.Name}, {city.StateName}, {city.CountryName}";
    }

    private Task Transition(Func<Guid, ShipmentTransitionRequest, Task> call, string defaultText, string success) => Run(async () =>
    {
        var location = await ScanLocation();
        await call(Id, new ShipmentTransitionRequest(location, string.IsNullOrWhiteSpace(description) ? defaultText : description.Trim()));
    }, success);

    private Task RecordPickup() => Transition((id, r) => Api.RecordPickupAsync(id, r), "Shipment picked up from sender", "Pickup recorded.");
    private Task ReceiveAtHub() => Transition((id, r) => Api.ReceiveAtOriginAsync(id, r), "Received at origin hub", "Received at the origin hub.");
    private Task RecordDispatch() => Transition((id, r) => Api.RecordDispatchAsync(id, r), "Dispatched for delivery", "Shipment dispatched.");
    private Task MarkOutForDelivery() => Transition((id, r) => Api.MarkOutForDeliveryAsync(id, r), "Out for delivery", ops?.OtpRequired == true ? "Out for delivery. A delivery code was sent to the recipient." : "Out for delivery.");
    private Task RetryDelivery() => Transition((id, r) => Api.RetryDeliveryAsync(id, r), "Out for delivery again", "Out for delivery again.");
    private Task ResendCode() => Run(() => Api.ResendOtpAsync(Id), "A new delivery code was sent to the recipient.");

    // ------------------------------------------------------------------ proof of delivery

    private async Task ClearSignature() => await JS.InvokeVoidAsync("ctPortal.signature.clear", "sigpad");

    private async Task UploadPhotos(InputFileChangeEventArgs e)
    {
        if (ops is null) return;
        uploading = true;
        podProblem = null;
        try
        {
            var room = ops.MaxPhotos - StagedPhotos.Count;
            foreach (var file in e.GetMultipleFiles(Math.Max(room, 1)).Take(room))
            {
                if (file.Size > ops.MaxPhotoBytes)
                {
                    podProblem = new ApiProblem(null, $"{file.Name} is larger than {ops.MaxPhotoBytes / 1024 / 1024} MB. Take the photo at a lower resolution.", new Dictionary<string, string[]>());
                    continue;
                }
                await using var stream = file.OpenReadStream(ops.MaxPhotoBytes);
                await Api.UploadPodFileAsync(Id, PodFileKinds.Photo, new Refit.StreamPart(stream, "photo", file.ContentType));
            }
        }
        catch (Exception ex) { podProblem = ApiProblem.From(ex); }
        finally { uploading = false; }
        await ReloadAsync();
    }

    private async Task RemoveFile(PodFileDto file)
    {
        try { await Api.DeletePodFileAsync(Id, file.Id); }
        catch (Exception ex) { podProblem = ApiProblem.From(ex); }
        await ReloadAsync();
    }

    private async Task SubmitPod()
    {
        if (busy || s is null || ops is null) return;
        busy = true;
        podProblem = null;
        createdShown = true;
        try
        {
            // A signature drawn now is uploaded first (validated and stripped by the API), then referenced in the proof.
            Guid? signatureId = StagedSignature?.Id;
            // Ask first: Blazor cannot turn a null JS result into a stream reference.
            if (!await JS.InvokeAsync<bool>("ctPortal.signature.isEmpty", "sigpad"))
            {
                var png = await JS.InvokeAsync<IJSStreamReference>("ctPortal.signature.png", "sigpad");
                await using var stream = await png.OpenReadStreamAsync(ops.MaxSignatureBytes);
                await using var buffer = new MemoryStream();
                await stream.CopyToAsync(buffer);
                buffer.Position = 0;
                signatureId = (await Api.UploadPodFileAsync(Id, PodFileKinds.Signature, new Refit.StreamPart(buffer, "signature.png", "image/png"))).Id;
                await png.DisposeAsync();
            }
            await Api.RecordPodAsync(Id, new PodRequest(recipientName.Trim(), Blank(deliveryNotes), null,
                Relationship: relationship, Otp: ops.OtpRequired ? otp.Trim() : null, SignatureFileId: signatureId,
                PhotoFileIds: StagedPhotos.Select(f => f.Id).ToList(),
                CodCollected: s.PaymentMode == "CashOnDelivery" ? (codCollected ? s.CodAmount : null) : null));
            Toasts.Success("Delivered. Proof of delivery saved.");
            otp = deliveryNotes = "";
            await ReloadAsync();
        }
        catch (Exception ex)
        {
            podProblem = ApiProblem.From(ex);
            await ReloadAsync();
        }
        finally { busy = false; }
    }

    // ------------------------------------------------------------------ dialogs

    private enum DialogKind { PickupFailed, DeliveryFailed, Hold, Resume, Return, CompleteReturn }

    private sealed class DialogState
    {
        public bool Open { get; set; }
        public DialogKind Kind { get; set; }
        public string Title { get; set; } = "";
        public string ConfirmText { get; set; } = "Save";
        public string? Intro { get; set; }
        public bool Danger { get; set; }
        public IReadOnlyList<(string Code, string Label)>? Reasons { get; set; }
        public string ReasonLabel { get; set; } = "Reason";
        public string? TextLabel { get; set; }
        public bool TextRequired { get; set; }
    }

    private bool DialogValid =>
        (dialog.Reasons is null || dialogReason != "") &&
        (!dialog.TextRequired || dialogText.Trim().Length > 0) &&
        !(dialog.Kind is DialogKind.PickupFailed or DialogKind.DeliveryFailed && dialogReason == "Other" && dialogText.Trim().Length == 0);

    private void Open(DialogState state, string reason = "")
    {
        dialog = state;
        dialogReason = reason;
        dialogText = "";
        dialogDate = null;
        dialogProblem = null;
        dialog.Open = true;
    }

    private Task OpenPickupFailure() { Open(new DialogState { Kind = DialogKind.PickupFailed, Title = "Pickup failed", ConfirmText = "Record failed pickup", Intro = "The booking stays open. Reschedule the pickup from the assignment panel or the pickup queue.", Reasons = PortalText.PickupFailureReasons, TextLabel = "What happened (internal)" }); return Task.CompletedTask; }
    private Task OpenDeliveryFailure() { Open(new DialogState { Kind = DialogKind.DeliveryFailed, Title = "Could not deliver", ConfirmText = "Record failed attempt", Intro = $"Attempt {ops?.DeliveryAttempts.Count ?? 1} of {ops?.MaxDeliveryAttempts}. Customers see “Delivery attempted”; the reason stays internal.", Reasons = PortalText.DeliveryFailureReasons, TextLabel = "Note (internal)" }); return Task.CompletedTask; }
    private Task OpenHold(string? type) { Open(new DialogState { Kind = DialogKind.Hold, Title = type == "Lost" ? "Report shipment missing" : "Raise an exception", ConfirmText = "Save exception", Intro = "Customers see a neutral status (for example “Under investigation”), never your explanation.", Reasons = type == "Lost" ? [("Lost", "Lost / missing")] : PortalText.HoldTypes.Where(h => h.Code != s?.Status).ToList(), ReasonLabel = "Exception", TextLabel = "Explanation for the team", TextRequired = true }, type ?? ""); return Task.CompletedTask; }
    private Task OpenResume() { Open(new DialogState { Kind = DialogKind.Resume, Title = "Resolve exception", ConfirmText = "Resume shipment", Intro = $"The shipment returns to “{PortalText.Status(ops?.HeldFromStatus ?? "")}”.", TextLabel = "How it was resolved (internal)" }); return Task.CompletedTask; }
    private Task OpenReturn() { Open(new DialogState { Kind = DialogKind.Return, Title = "Return to sender", ConfirmText = "Start return", Danger = true, Intro = "The shipment travels back to the booking branch, where it is handed to the sender. This cannot be undone.", Reasons = PortalText.ReturnReasons, TextLabel = "Note (internal)" }, AttemptsExhausted ? "MaxAttemptsReached" : ""); return Task.CompletedTask; }
    private Task OpenCompleteReturn() { Open(new DialogState { Kind = DialogKind.CompleteReturn, Title = "Hand back to sender", ConfirmText = "Confirm handover", Intro = "Confirm the sender (or their representative) received the shipment.", TextLabel = "Received by", TextRequired = true }); dialogText = s?.Sender.Name ?? ""; return Task.CompletedTask; }

    private async Task ConfirmDialogAsync()
    {
        if (busy) return;
        busy = true;
        dialogProblem = null;
        createdShown = true;
        var text = Blank(dialogText);
        try
        {
            var location = await ScanLocation();
            string success;
            switch (dialog.Kind)
            {
                case DialogKind.PickupFailed:
                    await Api.RecordPickupFailureAsync(Id, new PickupFailureRequest(location, dialogReason, text));
                    success = "Failed pickup recorded.";
                    break;
                case DialogKind.DeliveryFailed:
                    await Api.RecordFailedDeliveryAsync(Id, new DeliveryFailureRequest(location, null, dialogReason, text, dialogDate));
                    success = "Failed attempt recorded.";
                    break;
                case DialogKind.Hold:
                    await Api.PlaceOnHoldAsync(Id, new HoldRequest(dialogReason, text ?? "", location));
                    success = $"Marked {PortalText.Label(PortalText.HoldTypes, dialogReason).ToLowerInvariant()}.";
                    break;
                case DialogKind.Resume:
                    await Api.ResumeAsync(Id, new ResumeRequest(text, location));
                    success = "Exception resolved.";
                    break;
                case DialogKind.Return:
                    await Api.InitiateReturnAsync(Id, new ReturnRequest(dialogReason, text, location));
                    success = "Return to sender started.";
                    break;
                default:
                    await Api.CompleteReturnAsync(Id, new CompleteReturnRequest(text ?? "", location));
                    success = "Returned to the sender.";
                    break;
            }
            dialog.Open = false;
            Toasts.Success(success);
            await ReloadAsync();
        }
        catch (Exception ex) { dialogProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    // ------------------------------------------------------------------ assignment and cancellation

    private Task SaveBranch()
    {
        Guid? branchId = Guid.TryParse(selectedBranchId, out var parsed) ? parsed : null;
        return Run(() => Api.UpdateShipmentBranchAsync(Id, new UpdateShipmentBranchRequest(branchId)), branchId is null ? "Moved to Central / unassigned." : "Branch updated. Assign staff from the new branch.");
    }

    private Task SaveAssignments() => Run(() => Api.AssignShipmentAsync(Id, new AssignShipmentRequest(
        pickupStaffId == "" ? null : pickupStaffId, deliveryAgentId == "" ? null : deliveryAgentId,
        BeforePickup && pickupSchedule is { } local ? Time.ToUtc(local) : null)), "Assignment saved.");

    private void OpenCancel()
    {
        cancelReason = "";
        cancelProblem = null;
        cancelOpen = true;
    }

    private async Task ConfirmCancel()
    {
        if (s is null || busy) return;
        busy = true;
        cancelProblem = null;
        try
        {
            await Api.CancelShipmentAsync(Id, new CancelShipmentRequest(cancelReason.Trim(), s.RowVersion));
            cancelOpen = false;
            Toasts.Success($"{s.TrackingNumber} cancelled.");
            await ReloadAsync();
        }
        catch (Exception ex) { cancelProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
