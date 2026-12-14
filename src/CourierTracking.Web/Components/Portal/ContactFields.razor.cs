using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class ContactFields
{
    [Parameter, EditorRequired] public CourierTracking.Web.Components.Pages.Admin.ShipmentForm.ContactModel Model { get; set; } = default!;
    [Parameter, EditorRequired] public string Prefix { get; set; } = "";
    [Parameter] public ApiProblem? Problem { get; set; }
}
