namespace CourierTracking.Application.Features.Tracking;

/// <summary>Read-side port for public tracking. Implemented in Infrastructure.</summary>
public interface IPublicTrackingReader
{
    /// <param name="normalizedTrackingNumber">A value already normalised by <see cref="Domain.TrackingNumber.TryNormalize"/>.</param>
    Task<TrackingSnapshot?> FindAsync(string normalizedTrackingNumber, CancellationToken ct);
}

/// <summary>
/// Publishes "shipment changed" signals to live tracking subscribers.
/// Implementations must never throw: a failed push must not roll back or fail a committed shipment operation.
/// </summary>
public interface ITrackingUpdateNotifier
{
    Task ShipmentUpdatedAsync(string trackingNumber, CancellationToken ct = default);
}

/// <summary>Default notifier for hosts without real-time support.</summary>
public sealed class NullTrackingUpdateNotifier : ITrackingUpdateNotifier
{
    public Task ShipmentUpdatedAsync(string trackingNumber, CancellationToken ct = default) => Task.CompletedTask;
}
