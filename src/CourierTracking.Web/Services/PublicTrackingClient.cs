using System.Net;
using CourierTracking.Contracts;
using CourierTracking.Contracts.Api;
using CourierTracking.Domain;

namespace CourierTracking.Web.Services;

public enum TrackingViewKind
{
    Found,
    InvalidNumber,
    NotFound,
    RateLimited,
    Unavailable,
}

/// <summary>Result of one tracking lookup, shaped for the UI. Serialisable so it survives prerender → interactive.</summary>
public sealed record TrackingViewState(
    TrackingViewKind Kind,
    string Number,
    PublicTrackingDto? Shipment = null,
    int? RetryAfterSeconds = null);

/// <summary>
/// Calls the anonymous API tracking endpoint and maps every outcome (including network failures)
/// to a friendly <see cref="TrackingViewState"/>. Never throws for expected failures.
/// </summary>
public sealed class PublicTrackingClient(IPublicTrackingApi api, ILogger<PublicTrackingClient> logger)
{
    public async Task<TrackingViewState> TrackAsync(string? rawNumber, string? clientAddress, CancellationToken ct = default)
    {
        // Validate locally first: no API round trip (and no rate-limit charge) for obviously bad input.
        if (!TrackingNumber.TryNormalize(rawNumber, out var number))
            return new TrackingViewState(TrackingViewKind.InvalidNumber, rawNumber?.Trim() ?? "");

        try
        {
            using var response = await api.TrackAsync(number, string.IsNullOrWhiteSpace(clientAddress) ? null : clientAddress, ct);

            if (response.IsSuccessStatusCode && response.Content is { } shipment)
                return new TrackingViewState(TrackingViewKind.Found, number, shipment);

            return response.StatusCode switch
            {
                HttpStatusCode.NotFound => new TrackingViewState(TrackingViewKind.NotFound, number),
                HttpStatusCode.BadRequest => new TrackingViewState(TrackingViewKind.InvalidNumber, number),
                HttpStatusCode.TooManyRequests => new TrackingViewState(TrackingViewKind.RateLimited, number,
                    RetryAfterSeconds: RetryAfterSeconds(response.Headers.RetryAfter)),
                _ => LogUnavailable(number, $"HTTP {(int)response.StatusCode}", response.Error),
            };
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or Refit.ApiException or System.Text.Json.JsonException)
        {
            return LogUnavailable(number, ex.GetType().Name, ex);
        }
    }

    private TrackingViewState LogUnavailable(string number, string reason, Exception? ex)
    {
        logger.LogWarning(ex, "Public tracking API unavailable for {TrackingNumber}: {Reason}", number, reason);
        return new TrackingViewState(TrackingViewKind.Unavailable, number);
    }

    private static int RetryAfterSeconds(System.Net.Http.Headers.RetryConditionHeaderValue? header)
    {
        if (header?.Delta is { } delta) return Math.Max(1, (int)Math.Ceiling(delta.TotalSeconds));
        if (header?.Date is { } date) return Math.Max(1, (int)Math.Ceiling((date - DateTimeOffset.UtcNow).TotalSeconds));
        return 30;
    }
}
