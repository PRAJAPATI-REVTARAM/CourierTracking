using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Admin;

public partial class BranchDetails
{
    [Inject] private ICourierApi Api { get; set; } = default!;

    [Parameter] public Guid Id { get; set; }
    private BranchDetailsDto? d;
    private ApiProblem? problem;

    protected override async Task OnParametersSetAsync()
    {
        try { d = await Api.GetBranchAsync(Id); problem = null; }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }
}
