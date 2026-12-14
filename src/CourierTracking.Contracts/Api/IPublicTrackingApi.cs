using Refit;

namespace CourierTracking.Contracts.Api;

/// <summary>
/// Anonymous public tracking client. Unlike <see cref="ICourierApi"/>, it is not wired to the
/// staff JWT handler, so it works for visitors who are not signed in.
/// </summary>
public interface IPublicTrackingApi
{
    /// <param name="trackingNumber">Raw or normalised tracking number.</param>
    /// <param name="forwardedFor">
    /// End-user IP address, forwarded so that the API rate-limits per visitor rather than per Web server.
    /// The API only honours it when the Web server is a configured known proxy.
    /// </param>
    [Get("/api/v1/tracking/{trackingNumber}")]
    Task<IApiResponse<PublicTrackingDto>> TrackAsync(
        string trackingNumber,
        [Header("X-Forwarded-For")] string? forwardedFor = null,
        CancellationToken ct = default);
}
