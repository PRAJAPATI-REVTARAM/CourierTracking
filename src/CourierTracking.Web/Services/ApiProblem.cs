using System.Net;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Refit;

namespace CourierTracking.Web.Services;

/// <summary>
/// A readable description of a failed API call, taken from the API's ProblemDetails response.
/// Only the curated <c>detail</c>/<c>title</c> and validation messages are shown; the API never puts
/// exception text in them, so nothing internal reaches the screen.
/// </summary>
public sealed record ApiProblem(HttpStatusCode? Status, string Message, IReadOnlyDictionary<string, string[]> Errors)
{
    public bool IsConflict => Status == HttpStatusCode.Conflict;
    public bool SessionEnded => Status == HttpStatusCode.Unauthorized;

    /// <summary>First validation message for a field, matched case-insensitively (e.g. <c>Sender.Mobile</c>).</summary>
    public string? For(string field) =>
        Errors.FirstOrDefault(e => string.Equals(e.Key, field, StringComparison.OrdinalIgnoreCase)).Value?.FirstOrDefault();

    public static ApiProblem From(Exception exception) => exception switch
    {
        ApiException api => FromApi(api),
        HttpRequestException or TaskCanceledException => new(null, "The operations service could not be reached. Check your connection and try again.", Empty),
        // CourierApiAuthorizationHandler throws this when the sign-in cookie no longer holds an API token.
        InvalidOperationException => new(HttpStatusCode.Unauthorized, SessionMessage, Empty),
        _ => Unexpected(exception),
    };

    /// <summary>Set at startup so unexpected portal errors reach the server log; users only see a generic message.</summary>
    public static ILogger? Log { get; set; }

    private static ApiProblem Unexpected(Exception exception)
    {
        Log?.LogError(exception, "Unexpected error in a portal action");
        return new(null, "Something went wrong. Please try again.", Empty);
    }

    private const string SessionMessage = "Your session has ended. Sign in again to continue.";
    private static readonly IReadOnlyDictionary<string, string[]> Empty = new Dictionary<string, string[]>();

    private static ApiProblem FromApi(ApiException ex) => FromResponse(ex.StatusCode, ex.Content);

    /// <summary>For calls that return the raw response (file downloads) instead of throwing.</summary>
    public static ApiProblem FromResponse(HttpStatusCode? status, string? content)
    {
        string? detail = null, title = null;
        var errors = new Dictionary<string, string[]>(StringComparer.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(content))
        {
            try
            {
                using var json = JsonDocument.Parse(content);
                var root = json.RootElement;
                if (root.ValueKind == JsonValueKind.Object)
                {
                    detail = Text(root, "detail") ?? Text(root, "message");
                    title = Text(root, "title");
                    if (root.TryGetProperty("errors", out var e) && e.ValueKind == JsonValueKind.Object)
                        foreach (var field in e.EnumerateObject())
                            if (field.Value.ValueKind == JsonValueKind.Array)
                                errors[field.Name] = field.Value.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray();
                }
            }
            catch (JsonException) { }
        }

        var message = status switch
        {
            HttpStatusCode.Unauthorized => SessionMessage,
            HttpStatusCode.Forbidden => detail ?? "Your account is not allowed to do this.",
            HttpStatusCode.NotFound => detail ?? "The record no longer exists or is outside your access.",
            HttpStatusCode.TooManyRequests => "Too many requests. Wait a moment and try again.",
            HttpStatusCode.BadRequest when errors.Count > 0 => detail is { Length: > 0 } && !detail.StartsWith("One or more", StringComparison.Ordinal) ? detail : "Some fields need attention.",
            >= HttpStatusCode.InternalServerError => "The operations service had a problem. Please try again shortly.",
            _ => detail ?? title ?? "The request could not be completed.",
        };
        return new(status, message, errors);
    }

    private static string? Text(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString()) ? v.GetString() : null;
}
