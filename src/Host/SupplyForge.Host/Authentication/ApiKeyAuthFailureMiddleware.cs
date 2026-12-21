using Microsoft.AspNetCore.Http;

namespace SupplyForge.Host.Authentication;

/// <summary>
/// B4-4: wraps the authentication+authorization pipeline so that an ApiKey
/// auth failure on <c>/api/v1/api-keys/me</c> surfaces the exact ProblemDetails
/// body the endpoint produced before B4-4 (<c>missing_api_key</c> or
/// <c>invalid_api_key</c>). <see cref="AuthorizationMiddleware"/> sets status
/// 401 with an empty body on failure, so this middleware writes the body after
/// the rest of the pipeline has run (the response is not yet started).
/// </summary>
public sealed class ApiKeyAuthFailureMiddleware
{
    private const string FailureReasonKey = "ApiKey:FailureReason";

    private readonly RequestDelegate _next;

    public ApiKeyAuthFailureMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        await _next(context);

        if (context.Response.StatusCode != StatusCodes.Status401Unauthorized ||
            !context.Items.TryGetValue(FailureReasonKey, out var reason) ||
            reason is not string r)
        {
            return;
        }

        // AuthorizationMiddleware only set the status code; the response has
        // not started, so we can write the exact ProblemDetails body now.
        var title = r == "missing" ? "missing_api_key" : "invalid_api_key";
        var problem = Results.Problem(
            statusCode: StatusCodes.Status401Unauthorized,
            title: title,
            extensions: new Dictionary<string, object?> { ["code"] = title });
        await problem.ExecuteAsync(context);
    }
}
