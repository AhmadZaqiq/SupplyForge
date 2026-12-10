using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Host.Endpoints;

/// <summary>
/// AUDIT-READ-1 inc. 3 (PLT-041/PLT-045): thin HTTP exposure of the
/// branch-scoped audit search. All filtering, branch isolation (BRN-012),
/// paging and PLT-044 redaction live in <see cref="IAuditQuery"/>; this
/// endpoint only binds the query string, maps validation failures to the
/// shared 400 shape, and translates the service's
/// <see cref="BranchNotFoundException"/> to 404 (BRN-012) instead of
/// letting the global middleware surface it as a 500.
/// </summary>
public static class AuditEndpoints
{
    public static IEndpointRouteBuilder MapAuditEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapGet(ApiRoutes.Audit.Search, async (
            IAuditQuery query,
            string? actorId = null,
            string? actorType = null,
            string? entityType = null,
            string? entityId = null,
            string? action = null,
            Guid? branchId = null,
            string? correlationId = null,
            DateTimeOffset? from = null,
            DateTimeOffset? to = null,
            int page = 1,
            int pageSize = AuditLogQuery.DefaultPageSizeValue,
            CancellationToken ct = default) =>
        {
            if (page < 1 || pageSize < 1 || (from.HasValue && to.HasValue && from.Value > to.Value))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "validation_failed",
                    extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
            }

            try
            {
                var result = await query.SearchAsync(new AuditLogQuery(
                    ActorId: actorId,
                    ActorType: actorType,
                    EntityType: entityType,
                    EntityId: entityId,
                    Action: action,
                    BranchId: branchId,
                    CorrelationId: correlationId,
                    From: from,
                    To: to,
                    Page: page,
                    PageSize: pageSize), ct);

                return Results.Ok(result);
            }
            catch (BranchNotFoundException)
            {
                // BRN-012: a branch outside the caller's scope is reported
                // as not found (404) — never disclosed, never a 500.
                return Results.Problem(
                    statusCode: StatusCodes.Status404NotFound,
                    title: "not_found",
                    extensions: new Dictionary<string, object?> { ["code"] = "not_found" });
            }
        })
        // PLT-022: explicit perm:* policy — real check via IPermissionResolver.
        .RequireAuthorization(SupplyForgeAuthorization.AuditReadPolicy);

        return app;
    }
}
