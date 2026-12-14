using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class Skeleton
{
    [Parameter] public int Rows { get; set; } = 4;
}
