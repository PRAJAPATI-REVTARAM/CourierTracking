using System.Net;
using System.Net.Http.Headers;

namespace CourierTracking.Web.Services;

/// <summary>
/// Serves proof-of-delivery images to the signed-in portal user. The browser sends only its sign-in cookie; this
/// endpoint calls the API with the user's own token, so the API's shipment visibility rules decide access.
/// Responses are never cached and cannot be rendered as anything but an image.
/// </summary>
public static class PodFileProxy
{
    public const string ClientName = "courier-api-files";
    private static readonly HashSet<string> AllowedTypes = ["image/png", "image/jpeg"];

    public static async Task<IResult> GetAsync(Guid shipmentId, Guid fileId, HttpContext http, IHttpClientFactory clients, CancellationToken ct)
    {
        var token = http.User.FindFirst("courier_api_token")?.Value;
        if (string.IsNullOrWhiteSpace(token)) return Results.Unauthorized();

        using var request = new HttpRequestMessage(HttpMethod.Get, $"/api/v1/shipments/{shipmentId}/pod-files/{fileId}");
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token);
        HttpResponseMessage response;
        try
        {
            response = await clients.CreateClient(ClientName).SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct);
        }
        catch (HttpRequestException)
        {
            return Results.StatusCode(StatusCodes.Status502BadGateway);
        }
        http.Response.RegisterForDispose(response);

        if (response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden or HttpStatusCode.NotFound)
            return Results.NotFound();
        var contentType = response.Content.Headers.ContentType?.MediaType;
        if (!response.IsSuccessStatusCode || contentType is null || !AllowedTypes.Contains(contentType))
            return Results.StatusCode(StatusCodes.Status502BadGateway);

        http.Response.Headers.CacheControl = "private, no-store";
        http.Response.Headers.XContentTypeOptions = "nosniff";
        http.Response.Headers.ContentSecurityPolicy = "default-src 'none'; sandbox";
        return Results.Stream(await response.Content.ReadAsStreamAsync(ct), contentType);
    }
}
