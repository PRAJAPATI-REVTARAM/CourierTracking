using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class Manifests
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;
    [Inject] private NavigationManager Nav { get; set; } = default!;
    [Inject] private ToastService Toasts { get; set; } = default!;
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    private static readonly (string? Code, string Label)[] Directions = [(null, "All"), ("outbound", "Outbound"), ("inbound", "Inbound")];
    private List<ManifestSummaryDto> manifests = [];
    private List<BranchDto> branches = [];
    private List<BranchDirectoryDto> destinations = [];
    private ApiProblem? problem, createProblem;
    private string? direction;
    private string status = "", originId = "", destinationId = "", vehicle = "", driver = "", notes = "";
    private bool loading = true, busy, createOpen, isAdmin;
    private Guid? ownBranch;

    protected override async Task OnInitializedAsync()
    {
        var user = (await AuthState.GetAuthenticationStateAsync()).User;
        isAdmin = user.IsInRole("Admin");
        try
        {
            branches = await Api.GetBranchesAsync();
            ownBranch = isAdmin ? null : branches.FirstOrDefault()?.Id;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        await LoadAsync();
    }

    private async Task LoadAsync()
    {
        loading = true;
        try
        {
            manifests = await Api.GetManifestsAsync(direction, status == "" ? null : status);
            problem = null;
        }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
        finally { loading = false; }
    }

    private async Task SetDirection(string? code)
    {
        direction = code;
        await LoadAsync();
    }

    private async Task OpenCreate()
    {
        createProblem = null;
        originId = destinationId = vehicle = driver = notes = "";
        createOpen = true;
        createKey = Guid.NewGuid().ToString("N");
        // Branch managers can list only their own branch, so destinations come from a separate code-and-name directory.
        try { destinations = await Api.GetManifestDestinationsAsync(); }
        catch (Exception ex) { createProblem = ApiProblem.From(ex); }
    }

    private async Task CreateAsync()
    {
        if (busy || !Guid.TryParse(destinationId, out var destination)) return;
        busy = true;
        createProblem = null;
        try
        {
            Guid? origin = isAdmin && Guid.TryParse(originId, out var o) ? o : null;
            var created = await Api.CreateManifestAsync(new CreateManifestRequest(destination, origin, Blank(vehicle), Blank(driver), Blank(notes)), createKey);
            createOpen = false;
            Toasts.Success($"Manifest {created.Number} created. Scan shipments to load them.");
            Nav.NavigateTo($"/admin/manifests/{created.Id}");
        }
        catch (Exception ex) { createProblem = ApiProblem.From(ex); }
        finally { busy = false; }
    }

    // New key each time the dialog opens; a retry inside one dialog reuses it, so a timeout cannot open two manifests.
    private string createKey = Guid.NewGuid().ToString("N");

    private static string? Blank(string value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}
