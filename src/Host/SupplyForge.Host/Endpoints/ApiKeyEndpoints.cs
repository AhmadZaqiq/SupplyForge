using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.OpenApi;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.Host.OpenApi;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Application.Integrations;

namespace SupplyForge.Host.Endpoints;

public sealed record IssueApiKeyRequest(
    string Name,
    IReadOnlyList<string> PermissionCodes,
    DateTimeOffset? ExpiresAt);

public static class ApiKeyEndpoints
{
    public static IEndpointRouteBuilder MapApiKeyEndpoints(this IEndpointRouteBuilder app)
    {
        // Issue/revoke require interactive auth (SEC-10). X-Api-Key is for
        // Integration Client callers of business APIs, not for key management.
        app.MapPost(ApiRoutes.V1 + "/api-keys", async (
            [FromBody] IssueApiKeyRequest request,
            ApiKeyService service,
            CancellationToken ct) =>
        {
            if (string.IsNullOrWhiteSpace(request.Name) || request.PermissionCodes.Count == 0)
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "validation_failed",
                    extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
            }

            var issued = await service.IssueAsync(
                request.Name,
                request.PermissionCodes,
                request.ExpiresAt,
                createdByUserId: null,
                ct);

            // Secret returned once (ADR-009); never log or store plaintext.
            return Results.Created($"/api/v1/api-keys/{issued.Id}", new
            {
                id = issued.Id,
                publicId = issued.PublicId,
                secret = issued.Secret,
            });
        })
        // PLT-022: explicit perm:* policy — real check via IPermissionResolver (Step 2).
        .RequireAuthorization(SupplyForgeAuthorization.ApiKeyManagePolicy);

        app.MapDelete(ApiRoutes.V1 + "/api-keys/{id:guid}", async (
            Guid id,
            ApiKeyService service,
            CancellationToken ct) =>
        {
            var ok = await service.RevokeAsync(id, ct);
            return ok ? Results.NoContent() : Results.NotFound();
        })
        // PLT-022: explicit perm:* policy — real check via IPermissionResolver (Step 2).
        .RequireAuthorization(SupplyForgeAuthorization.ApiKeyManagePolicy);

        // INT-050 scope check surface: authenticate via X-Api-Key header (frozen ADR-009).
        // RequireAuthorization("ApiKey") runs the ApiKeyAuthenticationHandler and
        // fails closed (401) when no valid key is presented; JWT does not satisfy
        // this scheme, and an API key does not authenticate JWT-only endpoints.
        // ApiKeyAuthFailureMiddleware restores the exact ProblemDetails bodies
        // (missing_api_key / invalid_api_key) that RequireAuthorization would
        // otherwise flatten to an empty 401, so every status code, body and
        // response shape stays identical to the previous manual-check version.
        app.MapGet(ApiRoutes.V1 + "/api-keys/me", async (HttpContext http, CancellationToken ct) =>
        {
            var key = (ApiKey?)http.Items["ApiKey:AuthenticatedKey"];
            // Authorization guarantees the key is present when the ApiKey
            // scheme succeeded.
            return Results.Ok(new
            {
                id = key!.Id,
                publicId = key.PublicId,
                name = key.Name,
                scopes = key.Scopes.Select(s => s.PermissionCode).ToArray(),
            });
        })
        .RequireAuthorization("ApiKey")
        // INT-052: this route authenticates on the frozen X-Api-Key header in
        // its own handler (ADR-009), so the contract declares that scheme here.
        .AddOpenApiOperationTransformer((operation, context, ct) =>
        {
            // This route authenticates solely via X-Api-Key (ApiKey scheme),
            // not JWT Bearer. Replace any Bearer requirement added by the
            // global ApplyEndpointSecurity transformer so the contract declares
            // exactly one scheme: X-Api-Key (satisfies INT_052).
            operation.Security = [];
            operation.Security.Add(new OpenApiSecurityRequirement
            {
                [new OpenApiSecuritySchemeReference(SupplyForgeOpenApi.ApiKeySchemeId, context.Document)] = [],
            });
            return Task.CompletedTask;
        });

        return app;
    }
}
