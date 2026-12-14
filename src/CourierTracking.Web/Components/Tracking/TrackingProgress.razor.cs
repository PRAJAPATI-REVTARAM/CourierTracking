using CourierTracking.Contracts;
using CourierTracking.Web.Services;
using Microsoft.AspNetCore.Components;

namespace CourierTracking.Web.Components.Tracking;

public partial class TrackingProgress
{
    [Inject] private TrackingTimeFormatter Time { get; set; } = default!;

    [Parameter, EditorRequired] public IReadOnlyList<PublicTrackingStageDto> Stages { get; set; } = [];

    private static string StepIcon(PublicTrackingStageDto stage) => stage.State switch
    {
        TrackingStageStates.Completed => "check-plain",
        TrackingStageStates.Exception => "alert",
        _ => stage.Icon,
    };

    private static string StateLabel(string state) => state switch
    {
        TrackingStageStates.Completed => "Completed",
        TrackingStageStates.Current => "In progress",
        TrackingStageStates.Exception => "Needs attention",
        TrackingStageStates.Skipped => "Not reached",
        _ => "Pending",
    };
}
