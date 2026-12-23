using System.Text.Json;
using Microsoft.AspNetCore.Mvc;

namespace SupplyForge.Host.Middleware;

/// <summary>
/// ADR-006: ProblemDetails for errors + X-Correlation-ID accept/generate/echo.
/// </summary>
public sealed class CorrelationAndProblemDetailsMiddleware
{
    public const string CorrelationHeader = "X-Correlation-ID";
    private readonly RequestDelegate _next;
    private readonly ILogger<CorrelationAndProblemDetailsMiddleware> _logger;

    public CorrelationAndProblemDetailsMiddleware(
        RequestDelegate next,
        ILogger<CorrelationAndProblemDetailsMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var correlationId = context.Request.Headers[CorrelationHeader].FirstOrDefault();
        if (string.IsNullOrWhiteSpace(correlationId))
        {
            correlationId = Guid.NewGuid().ToString("N");
        }

        context.Response.Headers[CorrelationHeader] = correlationId;
        context.Items["CorrelationId"] = correlationId;

        using var scope = _logger.BeginScope(new Dictionary<string, object?>
        {
            ["CorrelationId"] = correlationId,
        });

        try
        {
            await _next(context);
        }
        catch (BadHttpRequestException ex) when (ex.StatusCode is >= 400 and < 500)
        {
            // Client errors raised by the server (e.g. Kestrel 413 for an
            // oversized body, 400 for a malformed request) must keep their
            // status instead of being flattened to 500.
            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.StatusCode = ex.StatusCode;
            context.Response.ContentType = "application/problem+json";

            var clientProblem = new ProblemDetails
            {
                Status = ex.StatusCode,
                Title = ex.Message,
                Type = "https://httpstatuses.com/" + ex.StatusCode,
                Extensions = { ["correlationId"] = correlationId, ["code"] = StatusCodeToCode(ex.StatusCode) },
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(clientProblem));
        }
        catch (Exception ex)
        {
            var currentUser = context.RequestServices.GetService(typeof(SupplyForge.PlatformCore.Contracts.Security.ICurrentUser)) as SupplyForge.PlatformCore.Contracts.Security.ICurrentUser;
            var branchScope = context.RequestServices.GetService(typeof(SupplyForge.PlatformCore.Contracts.Security.ICurrentBranchScope)) as SupplyForge.PlatformCore.Contracts.Security.ICurrentBranchScope;
            _logger.LogError(ex, "Unhandled exception correlation={CorrelationId} user={UserId} branch={BranchIds}", correlationId, currentUser?.UserId, branchScope?.BranchIds);

            if (context.Response.HasStarted)
            {
                throw;
            }

            context.Response.StatusCode = StatusCodes.Status500InternalServerError;
            context.Response.ContentType = "application/problem+json";

            var problem = new ProblemDetails
            {
                Status = StatusCodes.Status500InternalServerError,
                Title = "An unexpected error occurred.",
                Type = "https://httpstatuses.com/500",
                Extensions = { ["correlationId"] = correlationId, ["code"] = "internal_error" },
            };

            await context.Response.WriteAsync(JsonSerializer.Serialize(problem));
        }
    }

    private static string StatusCodeToCode(int statusCode) => statusCode switch
    {
        StatusCodes.Status400BadRequest => "bad_request",
        StatusCodes.Status401Unauthorized => "unauthorized",
        StatusCodes.Status403Forbidden => "forbidden",
        StatusCodes.Status404NotFound => "not_found",
        StatusCodes.Status409Conflict => "conflict",
        StatusCodes.Status413RequestEntityTooLarge => "request_too_large",
        StatusCodes.Status422UnprocessableEntity => "validation_failed",
        _ => "client_error",
    };
}
