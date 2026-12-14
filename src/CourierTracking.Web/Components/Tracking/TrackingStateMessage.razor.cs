using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingStateMessage
{
    [Parameter, EditorRequired] public TrackingViewKind Kind { get; set; }
    [Parameter] public string? Number { get; set; }
    [Parameter] public int? RetryAfterSeconds { get; set; }
    [Parameter] public EventCallback OnRetry { get; set; }

    private string Tone => Kind switch
    {
        TrackingViewKind.Unavailable => "danger",
        TrackingViewKind.RateLimited => "warning",
        _ => "neutral",
    };

    private string IconName => Kind switch
    {
        TrackingViewKind.NotFound => "search",
        TrackingViewKind.InvalidNumber => "alert",
        TrackingViewKind.RateLimited => "hourglass",
        _ => "offline",
    };

    private string Title => Kind switch
    {
        TrackingViewKind.NotFound => "We couldn't find that shipment",
        TrackingViewKind.InvalidNumber => "That tracking number isn't valid",
        TrackingViewKind.RateLimited => "Too many tracking requests",
        _ => "Tracking is temporarily unavailable",
    };

    private string Message => Kind switch
    {
        TrackingViewKind.NotFound => $"No shipment matches {Number}. Check the number and try again.",
        TrackingViewKind.InvalidNumber => "Tracking numbers contain only letters and digits.",
        TrackingViewKind.RateLimited => $"To protect our customers we limit how often tracking can be checked. Please wait about {CourierTracking.Application.Features.Tracking.RetryAfterText.Describe(RetryAfterSeconds ?? 30)} and try again.",
        _ => "We couldn't reach our tracking service just now. Your shipment information is safe — please try again in a moment.",
    };
}
