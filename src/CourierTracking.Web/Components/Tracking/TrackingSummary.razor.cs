using CourierTracking.Contracts;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingSummary
{
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    [Parameter, EditorRequired] public PublicTrackingDto Shipment { get; set; } = null!;
    [Parameter] public LiveConnectionState LiveState { get; set; }
    /// <summary>True when this page is subscribed to live updates for the shipment.</summary>
    [Parameter] public bool Watching { get; set; }
    [Parameter] public bool Refreshing { get; set; }
    [Parameter] public EventCallback OnRefresh { get; set; }

    private string CurrentIcon => Shipment.Events.LastOrDefault()?.Icon ?? "info";
    private string? LatestLocation => Shipment.Events.LastOrDefault(e => e.Location is not null)?.Location;

    private int ProgressPercent
    {
        get
        {
            var stages = Shipment.Stages;
            if (stages.Count < 2) return 0;
            var done = stages.Count(s => s.State is TrackingStageStates.Completed);
            var active = stages.Any(s => s.State is TrackingStageStates.Current or TrackingStageStates.Exception) ? 0.5 : 0;
            return (int)Math.Round(Math.Min(1, Math.Max(0, (done - 1 + active) / (stages.Count - 1))) * 100);
        }
    }

    private string LiveCss => Shipment.IsTerminal ? "final"
        : Watching && LiveState == LiveConnectionState.Connected ? "live"
        : Watching && LiveState is LiveConnectionState.Connecting or LiveConnectionState.Reconnecting ? "connecting"
        : "offline";

    private string LiveText => LiveCss switch
    {
        "final" => "Final status — no further updates expected",
        "live" => "Live — new updates appear automatically",
        "connecting" => "Connecting to live updates…",
        _ => "Showing the latest recorded event · refresh to check for updates",
    };
}
