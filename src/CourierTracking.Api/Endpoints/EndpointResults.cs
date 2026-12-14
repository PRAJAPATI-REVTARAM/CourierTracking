using FluentValidation;

namespace CourierTracking.Api.Endpoints;

/// <summary>Consistent ProblemDetails responses for the operations API.</summary>
internal static class EndpointResults
{
    public static async Task<IResult?> ValidateRequestAsync<T>(this IValidator<T> validator, T request, CancellationToken ct)
    {
        if (request is null) return Invalid("body", "A request body is required.");
        var result = await validator.ValidateAsync(request, ct);
        return result.IsValid ? null : TypedResults.ValidationProblem(result.ToDictionary(), title: "Please correct the highlighted fields.");
    }

    public static IResult Invalid(string field, string message) =>
        TypedResults.ValidationProblem(new Dictionary<string, string[]> { [field] = [message] }, title: "Please correct the highlighted fields.");

    public static IResult BadRequest(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status400BadRequest, title: "The request could not be completed");
    public static IResult Conflict(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status409Conflict, title: "The request conflicts with the current state");
    public static IResult NotFound(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status404NotFound, title: "Not found");
    public static IResult Forbidden(string detail) => TypedResults.Problem(detail, statusCode: StatusCodes.Status403Forbidden, title: "Not permitted");
}
