using CourierTracking.Contracts.Api;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;
using Microsoft.AspNetCore.Components.Authorization;

namespace CourierTracking.Web.Components.Pages.Admin.Reports;

public partial class Reports
{
    [Inject] private ICourierApi Api { get; set; } = default!;
    [Inject] private AuthenticationStateProvider AuthState { get; set; } = default!;

    private List<ReportDefinitionDto>? definitions;
    private ApiProblem? problem;
    private bool isAdmin;

    private string Subtitle => isAdmin
        ? "Operational, performance and financial reports for every branch. Open one to filter it, then export to CSV, Excel or PDF, or print it."
        : "Reports for your branch. Open one to filter it, then export to CSV, Excel or PDF, or print it.";

    protected override async Task OnInitializedAsync()
    {
        isAdmin = PortalClaims.PrimaryRole((await AuthState.GetAuthenticationStateAsync()).User) == "Admin";
        try { definitions = await Api.GetReportsAsync(); }
        catch (Exception ex) { problem = ApiProblem.From(ex); }
    }

    private static string GroupId(string group) => "report-group-" + group.ToLowerInvariant();
}
