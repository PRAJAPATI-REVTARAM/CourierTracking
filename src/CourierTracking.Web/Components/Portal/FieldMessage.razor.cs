using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class FieldMessage
{
    [Parameter] public ApiProblem? Problem { get; set; }
    [Parameter, EditorRequired] public string Field { get; set; } = "";
}
