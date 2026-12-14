using System.Globalization;
using CourierTracking.Application.Features.Tracking;
using CourierTracking.Contracts;
using Microsoft.AspNetCore.Http.HttpResults;

namespace CourierTracking.Api.Tracking;

public static class PublicTrackingEndpoints
{
    public static IEndpointRouteBuilder MapPublicTrackingEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet("/api/v1/tracking/{trackingNumber}", GetTrackingAsync)
            .WithName("GetPublicTracking")
            .WithTags("Public tracking")
            .WithSummary("Track a shipment by tracking number (anonymous).")
            .WithDescription(
                "Returns a public-safe view: status, city-level route, milestones and recorded events. " +
                "Personal data, addresses and operator notes are never included. Rate limited per client, " +
                "with an additional limit on not-found lookups to deter enumeration.")
            .AllowAnonymous()
            .ProducesProblem(StatusCodes.Status400BadRequest)
            .ProducesProblem(StatusCodes.Status404NotFound)
            .ProducesProblem(StatusCodes.Status429TooManyRequests)
            .ProducesProblem(StatusCodes.Status503ServiceUnavailable);

        app.MapHub<TrackingHub>(TrackingHubContract.Path)
            .RequireRateLimiting(TrackingRateLimits.HubPolicy);

        return app;
    }

    internal static async Task<Results<Ok<PublicTrackingDto>, ProblemHttpResult>> GetTrackingAsync(
        string trackingNumber, HttpContext http, PublicTrackingService tracking, CancellationToken ct)
    {
        // Responses are per-shipment and change with each event: never let shared caches store them.
        http.Response.Headers.CacheControl = "no-store";
        http.Response.Headers["X-Robots-Tag"] = "noindex, nofollow";

        // RemoteIpAddress is the end user once UseForwardedHeaders has processed a trusted proxy's header.
        var client = http.Connection.RemoteIpAddress?.ToString();
        var result = await tracking.TrackAsync(trackingNumber, client, ct);

        switch (result.Outcome)
        {
            case TrackingLookupOutcome.Found:
                return TypedResults.Ok(result.Shipment!);
            case TrackingLookupOutcome.InvalidNumber:
                return Problem(StatusCodes.Status400BadRequest, "Invalid tracking number",
                    "Tracking numbers contain 8 to 32 letters and digits, for example CRX2026000001.",
                    TrackingProblemCodes.InvalidTrackingNumber);
            case TrackingLookupOutcome.NotFound:
                return Problem(StatusCodes.Status404NotFound, "Shipment not found",
                    "No shipment matches this tracking number. Check the number and try again.",
                    TrackingProblemCodes.NotFound);
            case TrackingLookupOutcome.RateLimited:
                var seconds = (int)Math.Ceiling((result.RetryAfter ?? TimeSpan.FromSeconds(30)).TotalSeconds);
                http.Response.Headers.RetryAfter = seconds.ToString(CultureInfo.InvariantCulture);
                return Problem(StatusCodes.Status429TooManyRequests, "Too many tracking requests",
                    $"Please wait about {RetryAfterText.Describe(seconds)} before tracking again.",
                    TrackingProblemCodes.RateLimited);
            default:
                return Problem(StatusCodes.Status503ServiceUnavailable, "Tracking temporarily unavailable",
                    "We couldn't retrieve tracking information right now. Please try again shortly.",
                    TrackingProblemCodes.Unavailable);
        }
    }

    private static ProblemHttpResult Problem(int status, string title, string detail, string code) =>
        TypedResults.Problem(detail: detail, statusCode: status, title: title,
            extensions: new Dictionary<string, object?> { ["code"] = code });
}

public static class TrackingRateLimits
{
    public const string HubPolicy = "tracking-hub";
}
