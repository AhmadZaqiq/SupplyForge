using Microsoft.Extensions.Options;

namespace SupplyForge.Host.Security;

/// <summary>
/// B4-2: security headers on every response, plus <c>Cache-Control: no-store</c>
/// on the authentication endpoints (/api/v1/auth/*). HSTS and HTTPS
/// redirection are applied separately and only when
/// <see cref="SecurityOptions.EnforceHttps"/> is true (see Program.cs).
/// </summary>
public sealed class SecurityHeadersMiddleware
{
    public const string AuthNoStorePrefix = "/api/v1/auth";

    private readonly RequestDelegate _next;
    private readonly ILogger<SecurityHeadersMiddleware> _logger;

    public SecurityHeadersMiddleware(RequestDelegate next, ILogger<SecurityHeadersMiddleware> logger)
    {
        _next = next;
        _logger = logger;
    }

    public async Task InvokeAsync(HttpContext context)
    {
        var headers = context.Response.Headers;

        headers["X-Content-Type-Options"] = "nosniff";
        headers["X-Frame-Options"] = "DENY";
        headers["Referrer-Policy"] = "no-referrer";
        // Strict CSP for a JSON API: nothing renders, no framing, no forms.
        headers["Content-Security-Policy"] =
            "default-src 'none'; frame-ancestors 'none'; base-uri 'none'; form-action 'none'";

        if (context.Request.Path.StartsWithSegments(AuthNoStorePrefix))
        {
            headers["Cache-Control"] = "no-store";
            headers["Pragma"] = "no-cache";
        }

        await _next(context);
    }
}
