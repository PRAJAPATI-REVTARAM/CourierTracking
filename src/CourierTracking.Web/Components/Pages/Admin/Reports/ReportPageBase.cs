using CourierTracking.Contracts.Api;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Pages.Admin.Reports;

/// <summary>
/// The report filters as they appear in the address, shared by the report page and its print view so that a filtered report can be
/// bookmarked, shared or printed exactly as it is on screen. The API validates every value and applies the caller's branch scope.
/// </summary>
public abstract class ReportPageBase : ComponentBase
{
    [Inject] protected NavigationManager Nav { get; set; } = default!;

    [Parameter] public string Kind { get; set; } = "";
    [SupplyParameterFromQuery(Name = "from")] public string? FromQuery { get; set; }
    [SupplyParameterFromQuery(Name = "to")] public string? ToQuery { get; set; }
    [SupplyParameterFromQuery(Name = "branch")] public Guid? BranchQuery { get; set; }
    [SupplyParameterFromQuery(Name = "status")] public string? StatusQuery { get; set; }
    [SupplyParameterFromQuery(Name = "service")] public string? ServiceQuery { get; set; }
    [SupplyParameterFromQuery(Name = "payment")] public string? PaymentQuery { get; set; }
    [SupplyParameterFromQuery(Name = "cod")] public string? CodQuery { get; set; }
    [SupplyParameterFromQuery(Name = "reason")] public string? ReasonQuery { get; set; }
    [SupplyParameterFromQuery(Name = "role")] public string? RoleQuery { get; set; }
    [SupplyParameterFromQuery(Name = "group")] public string? GroupQuery { get; set; }
    [SupplyParameterFromQuery(Name = "void")] public bool? VoidQuery { get; set; }
    [SupplyParameterFromQuery(Name = "q")] public string? SearchQuery { get; set; }
    [SupplyParameterFromQuery(Name = "page")] public int? PageQuery { get; set; }

    /// <summary>Changes when anything that affects the report changes; used to skip reloading on unrelated renders.</summary>
    protected string FilterKey => string.Join('|', Kind, FromQuery, ToQuery, BranchQuery, StatusQuery, ServiceQuery, PaymentQuery, CodQuery,
        ReasonQuery, RoleQuery, GroupQuery, VoidQuery, SearchQuery, PageQuery);

    protected ReportQuery BuildQuery(int? page, int? pageSize) => new()
    {
        From = FromQuery, To = ToQuery, BranchId = BranchQuery, Status = StatusQuery, ServiceType = ServiceQuery, PaymentMode = PaymentQuery,
        CodStatus = CodQuery, ReturnReason = ReasonQuery, Role = RoleQuery, GroupBy = GroupQuery, IncludeVoid = VoidQuery, Search = SearchQuery,
        Page = page, PageSize = pageSize,
    };

    /// <summary>The current filters as a query string (without the page), for links between the report and its print view.</summary>
    protected string FilterQueryString
    {
        get
        {
            var uri = Nav.GetUriWithQueryParameters("/", new Dictionary<string, object?>
            {
                ["from"] = FromQuery, ["to"] = ToQuery, ["branch"] = BranchQuery, ["status"] = StatusQuery, ["service"] = ServiceQuery,
                ["payment"] = PaymentQuery, ["cod"] = CodQuery, ["reason"] = ReasonQuery, ["role"] = RoleQuery, ["group"] = GroupQuery,
                ["void"] = VoidQuery, ["q"] = SearchQuery,
            });
            var at = uri.IndexOf('?');
            return at < 0 ? "" : uri[at..];
        }
    }

    protected static string KindSegment(string kind) => Uri.EscapeDataString(kind);
}
