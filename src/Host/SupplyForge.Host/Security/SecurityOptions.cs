using Microsoft.Extensions.Configuration;

namespace SupplyForge.Host.Security;

/// <summary>
/// B4-2: configuration for the HTTP-hardening layer (security headers, optional
/// HSTS/HTTPS redirection, request body size limit, CORS). Bound from the
/// "Security" and "Cors" sections; override per value with environment
/// variables (Security__EnforceHttps, Cors__AllowedOrigins:0, ...).
/// </summary>
public sealed class SecurityOptions
{
    public const string SecuritySection = "Security";
    public const string CorsSection = "Cors";

    /// <summary>
    /// Turn on HSTS and HTTPS redirection. Default false because the container
    /// serves plain HTTP behind a proxy; enabling it in that topology would
    /// redirect clients to https:// before the proxy terminates TLS.
    /// </summary>
    public bool EnforceHttps { get; set; }

    /// <summary>
    /// Maximum request body size in bytes (Kestrel MaxRequestBodyBytes). Sized
    /// for the largest legitimate JSON payload: the codebase has no
    /// IFormFile/multipart upload endpoints (verified), so a single generous
    /// limit covers large JSON writes. Override per-endpoint if a future large
    /// upload needs a bigger cap.
    /// </summary>
    public long MaxRequestBodyBytes { get; set; } = 10 * 1024 * 1024; // 10 MB

    /// <summary>
    /// Explicit CORS allowed origins. Empty (default) = no cross-origin access,
    /// which is the same effective behaviour as today (no CORS middleware, so
    /// browser cross-origin requests are not granted).
    /// </summary>
    public string[] AllowedOrigins { get; set; } = Array.Empty<string>();

    public static SecurityOptions Bind(IConfiguration configuration)
    {
        var options = configuration.GetSection(SecuritySection).Get<SecurityOptions>()
            ?? new SecurityOptions();
        options.Validate();
        return options;
    }

    public void Validate()
    {
        if (MaxRequestBodyBytes < 1024)
        {
            throw new InvalidOperationException(
                "Security:MaxRequestBodyBytes must be at least 1024 bytes.");
        }

        if (AllowedOrigins is null)
        {
            AllowedOrigins = Array.Empty<string>();
        }
    }
}
