using System.Security.Claims;
using System.Text.Encodings.Web;
using Microsoft.AspNetCore.Authentication;
using Microsoft.Extensions.Options;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Application.Integrations;

namespace SupplyForge.Host.Authentication;

/// <summary>
/// B4-4: "ApiKey" authentication scheme (header X-Api-Key). Authenticates by
/// calling the existing <see cref="ApiKeyService.AuthenticateAsync"/>, which
/// hashes the secret and matches it against the stored hash, returning null
/// for missing, revoked or expired keys. The secret value is never logged.
/// Returns NoResult when no header is present (so other schemes may be tried)
/// and Fail when a header is present but does not authenticate.
/// </summary>
public sealed class ApiKeyAuthenticationHandler : AuthenticationHandler<AuthenticationSchemeOptions>
{
    private readonly ApiKeyService _service;

    public ApiKeyAuthenticationHandler(
        IOptionsMonitor<AuthenticationSchemeOptions> options,
        ILoggerFactory logger,
        UrlEncoder encoder,
        ApiKeyService service)
        : base(options, logger, encoder)
    {
        _service = service;
    }

    protected override async Task<AuthenticateResult> HandleAuthenticateAsync()
    {
        if (!Request.Headers.TryGetValue("X-Api-Key", out var header) ||
            string.IsNullOrWhiteSpace(header))
        {
            // No key presented: not authenticated via this scheme, but do not
            // fail — another scheme (e.g. JWT Bearer) may still authenticate.
            Context.Items["ApiKey:FailureReason"] = "missing";
            return AuthenticateResult.NoResult();
        }

        var key = await _service.AuthenticateAsync(header.ToString(), Context.RequestAborted);
        if (key is null)
        {
            // Header present but the secret does not match an active key.
            Context.Items["ApiKey:FailureReason"] = "invalid";
            return AuthenticateResult.Fail("invalid_api_key");
        }

        Context.Items["ApiKey:AuthenticatedKey"] = key;
        var claims = new[]
        {
            new Claim(ClaimTypes.NameIdentifier, key.Id.ToString()),
            new Claim(ClaimTypes.Name, key.PublicId),
        };
        var identity = new ClaimsIdentity(claims, Scheme.Name);
        var principal = new ClaimsPrincipal(identity);
        var ticket = new AuthenticationTicket(principal, Scheme.Name);
        return AuthenticateResult.Success(ticket);
    }
}
