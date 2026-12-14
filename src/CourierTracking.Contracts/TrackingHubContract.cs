namespace CourierTracking.Contracts;

/// <summary>Shared names for the anonymous shipment-tracking SignalR hub hosted by CourierTracking.Api.</summary>
public static class TrackingHubContract
{
    public const string Path = "/hubs/tracking";

    /// <summary>Server method: <c>Task Subscribe(string trackingNumber)</c>.</summary>
    public const string Subscribe = "Subscribe";

    /// <summary>Server method: <c>Task Unsubscribe(string trackingNumber)</c>.</summary>
    public const string Unsubscribe = "Unsubscribe";

    /// <summary>Client method invoked with a <see cref="PublicTrackingDto"/> when a shipment receives a new event.</summary>
    public const string TrackingUpdated = nameof(ITrackingClient.TrackingUpdated);

    /// <summary>SignalR group for one normalised tracking number.</summary>
    public static string GroupName(string normalizedTrackingNumber) => "track:" + normalizedTrackingNumber;
}

/// <summary>Strongly typed client contract for the tracking hub.</summary>
public interface ITrackingClient
{
    Task TrackingUpdated(PublicTrackingDto update);
}
