using CourierTracking.Application.Common;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Portal;

public partial class Barcode
{
    private const int Quiet = 10;
    [Parameter, EditorRequired] public string Value { get; set; } = "";
    [Parameter] public int Height { get; set; } = 40;
    private IReadOnlyList<int> widths = [];
    private int TotalModules => widths.Sum() + Quiet * 2;
    protected override void OnParametersSet() => widths = Code128.Widths(Value);
}
