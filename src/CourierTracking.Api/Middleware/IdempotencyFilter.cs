using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using CourierTracking.Infrastructure;
using CourierTracking.Infrastructure.Persistence;
using Microsoft.AspNetCore.Http.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace CourierTracking.Api.Middleware;

/// <summary>
/// Optional Idempotency-Key support for create endpoints (shipments, invoices, manifests).
/// <list type="bullet">
/// <item>No header: the request runs as usual.</item>
/// <item>First request with a key: a placeholder row is inserted (the unique index lets only one request in), the endpoint
/// runs, and a successful response is stored for 24 hours. A failed request removes the placeholder so it can be retried.</item>
/// <item>Retry with the same key and body: the stored response is returned with "Idempotency-Replayed: true".</item>
/// <item>Same key, different body: 422. Same key while the first request is still running: 409.</item>
/// </list>
/// </summary>
public sealed class IdempotencyFilter : IEndpointFilter
{
    public const string Header = "Idempotency-Key";
    public static readonly TimeSpan Lifetime = TimeSpan.FromHours(24);

    public async ValueTask<object?> InvokeAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        var key = http.Request.Headers[Header].ToString().Trim();
        if (key.Length == 0) return await next(context);
        if (key.Length > 100)
            return TypedResults.Problem("Idempotency-Key is limited to 100 characters.", statusCode: StatusCodes.Status400BadRequest, title: "Invalid Idempotency-Key");
        var userId = http.User.FindFirstValue(ClaimTypes.NameIdentifier);
        if (userId is null) return await next(context);

        var services = http.RequestServices;
        var json = services.GetRequiredService<IOptions<JsonOptions>>().Value.SerializerOptions;
        var time = services.GetRequiredService<TimeProvider>();
        var endpoint = $"{http.Request.Method} {http.Request.Path}";
        // The bound request body (and route values) stand for "the same request".
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(endpoint + "\n" + JsonSerializer.Serialize(
            context.Arguments.Where(a => a?.GetType().Namespace?.StartsWith("CourierTracking.Contracts", StringComparison.Ordinal) == true || a is Guid), json)));

        var factory = services.GetRequiredService<IDbContextFactory<AppDbContext>>();
        await using (var db = await factory.CreateDbContextAsync(http.RequestAborted))
        {
            var now = time.GetUtcNow().UtcDateTime;
            var existing = await db.IdempotencyRecords.AsNoTracking().SingleOrDefaultAsync(r => r.UserId == userId && r.Key == key, http.RequestAborted);
            if (existing is not null && existing.ExpiresUtc <= now)
            {
                await db.IdempotencyRecords.Where(r => r.Id == existing.Id).ExecuteDeleteAsync(http.RequestAborted);
                existing = null;
            }
            if (existing is not null) return Replay(http, existing, endpoint, hash);

            db.IdempotencyRecords.Add(new IdempotencyRecord
            {
                UserId = userId, Key = key, Endpoint = endpoint, RequestHash = hash, CreatedUtc = now, ExpiresUtc = now.Add(Lifetime),
            });
            try { await db.SaveChangesAsync(http.RequestAborted); }
            catch (DbUpdateException ex) when (ex.InnerException is SqlException { Number: 2601 or 2627 })
            {
                // Another request with this key got in first.
                var winner = await db.IdempotencyRecords.AsNoTracking().SingleAsync(r => r.UserId == userId && r.Key == key, http.RequestAborted);
                return Replay(http, winner, endpoint, hash);
            }
        }

        object? result;
        try { result = await next(context); }
        catch
        {
            await ForgetAsync(factory, userId, key);
            throw;
        }

        var status = (result as IStatusCodeHttpResult)?.StatusCode ?? StatusCodes.Status200OK;
        if (status is < 200 or >= 300)
        {
            await ForgetAsync(factory, userId, key); // validation errors and conflicts can be fixed and sent again with the same key
            return result;
        }
        var body = result is IValueHttpResult { Value: { } value } ? JsonSerializer.Serialize(value, value.GetType(), json) : null;
        // Created<T>, CreatedAtRoute<T> and Accepted<T> all expose Location.
        var location = result?.GetType().GetProperty("Location")?.GetValue(result) as string;
        await using (var db = await factory.CreateDbContextAsync(CancellationToken.None))
            await db.IdempotencyRecords.Where(r => r.UserId == userId && r.Key == key).ExecuteUpdateAsync(s => s
                .SetProperty(r => r.StatusCode, status).SetProperty(r => r.ResponseBody, body)
                .SetProperty(r => r.Location, string.IsNullOrEmpty(location) ? null : location), CancellationToken.None);
        return result;
    }

    private static IResult Replay(HttpContext http, IdempotencyRecord record, string endpoint, byte[] hash)
    {
        if (record.Endpoint != endpoint || !CryptographicOperations.FixedTimeEquals(record.RequestHash, hash))
            return TypedResults.Problem("This Idempotency-Key was already used for a different request. Use a new key for a new request.",
                statusCode: StatusCodes.Status422UnprocessableEntity, title: "Idempotency-Key reused");
        if (record.StatusCode is not { } status)
            return TypedResults.Problem("The first request with this Idempotency-Key is still being processed. Try again shortly.",
                statusCode: StatusCodes.Status409Conflict, title: "Request in progress");
        http.Response.Headers["Idempotency-Replayed"] = "true";
        if (record.Location is not null) http.Response.Headers.Location = record.Location;
        return record.ResponseBody is null ? Results.StatusCode(status) : Results.Text(record.ResponseBody, "application/json", Encoding.UTF8, status);
    }

    private static async Task ForgetAsync(IDbContextFactory<AppDbContext> factory, string userId, string key)
    {
        await using var db = await factory.CreateDbContextAsync(CancellationToken.None);
        await db.IdempotencyRecords.Where(r => r.UserId == userId && r.Key == key && r.StatusCode == null).ExecuteDeleteAsync(CancellationToken.None);
    }
}
