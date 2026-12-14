using System.Data.Common;
using CourierTracking.Application.Common;
using CourierTracking.Domain;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Mvc;

namespace CourierTracking.Api.Middleware;

/// <summary>
/// Maps business-rule (409), domain validation (400) and not-found (404) exceptions to ProblemDetails with their curated
/// message. Anything else is logged server-side and answered without exception messages or stack traces. Database connectivity failures map to 503 so that clients
/// can tell a transient outage from a defect.
/// </summary>
public sealed class ApiExceptionHandler(IProblemDetailsService problemDetails, ILogger<ApiExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        if (exception is OperationCanceledException && httpContext.RequestAborted.IsCancellationRequested)
        {
            // The client went away; there is nobody to answer.
            return true;
        }

        // Malformed requests (missing required query value, unreadable body). Minimal APIs throw these only in
        // Development (elsewhere they answer 400 directly); answer the same 400 in every environment.
        if (exception is BadHttpRequestException badRequest)
        {
            httpContext.Response.StatusCode = badRequest.StatusCode;
            return await problemDetails.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = new ProblemDetails { Status = badRequest.StatusCode, Title = "The request is not valid", Detail = "A required value is missing or the request body could not be read." },
            });
        }

        // Rule violations raised by the domain and application layers carry curated, user-facing messages.
        var known = exception switch
        {
            ForbiddenOperationException => (StatusCodes.Status403Forbidden, "Not permitted"),
            BusinessRuleException => (StatusCodes.Status409Conflict, "The request conflicts with the current state"),
            DomainValidationException => (StatusCodes.Status400BadRequest, "The request is not valid"),
            KeyNotFoundException => (StatusCodes.Status404NotFound, "Not found"),
            _ => ((int, string)?)null,
        };
        if (known is var (knownStatus, knownTitle))
        {
            logger.LogInformation("Request rejected for {Method} {Path}: {Reason}", httpContext.Request.Method, httpContext.Request.Path, exception.Message);
            httpContext.Response.StatusCode = knownStatus;
            return await problemDetails.TryWriteAsync(new ProblemDetailsContext
            {
                HttpContext = httpContext,
                ProblemDetails = new ProblemDetails { Status = knownStatus, Title = knownTitle, Detail = exception.Message },
            });
        }

        var unavailable = exception is DbException or TimeoutException;
        var status = unavailable ? StatusCodes.Status503ServiceUnavailable : StatusCodes.Status500InternalServerError;

        logger.LogError(exception, "Unhandled exception for {Method} {Path}", httpContext.Request.Method, httpContext.Request.Path);

        httpContext.Response.StatusCode = status;
        return await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = new ProblemDetails
            {
                Status = status,
                Title = unavailable ? "Service temporarily unavailable" : "An unexpected error occurred",
                Detail = unavailable
                    ? "A required service is temporarily unavailable. Please try again shortly."
                    : "The request could not be completed. Quote the trace identifier when contacting support.",
            },
        });
    }
}
