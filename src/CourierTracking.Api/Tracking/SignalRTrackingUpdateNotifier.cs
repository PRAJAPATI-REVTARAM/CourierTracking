using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using Microsoft.AspNetCore.SignalR;

namespace CourierTracking.Api.Tracking;

/// <summary>
/// Refreshes the cached public view and pushes it to subscribers of that tracking number.
/// The pushed payload is the same public-safe DTO the REST endpoint returns.
/// Best-effort: clients that miss a push still get current data on their next lookup.
/// </summary>
public sealed class SignalRTrackingUpdateNotifier(
    IHubContext<TrackingHub, ITrackingClient> hub,
    PublicTrackingService tracking,
    ILogger<SignalRTrackingUpdateNotifier> logger) : ITrackingUpdateNotifier
{
    public async Task ShipmentUpdatedAsync(string trackingNumber, CancellationToken ct = default)
    {
        try
        {
            var update = await tracking.GetLatestAsync(trackingNumber, ct);
            if (update is null) return;
            await hub.Clients.Group(TrackingHubContract.GroupName(update.TrackingNumber)).TrackingUpdated(update);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not push live tracking update for {TrackingNumber}", trackingNumber);
        }
    }
}
