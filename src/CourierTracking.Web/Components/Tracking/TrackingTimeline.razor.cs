using CourierTracking.Contracts;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingTimeline
{
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    /// <summary>Events in chronological order (as returned by the API).</summary>
    [Parameter, EditorRequired] public IReadOnlyList<PublicTrackingEventDto> Events { get; set; } = [];

    private bool newestFirst;

    private IEnumerable<PublicTrackingEventDto> Ordered => newestFirst ? Events.Reverse() : Events;
}
