using System.Text.Json;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.Integrations.Contracts.Outbox;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Shared.Auditing;

namespace SupplyForge.Host.Endpoints;

public static class OutboxEndpoints
{
    public static IEndpointRouteBuilder MapOutboxEndpoints(this IEndpointRouteBuilder app)
    {
        // E1: dead-letter read API — bounded list, deterministic ordering,
        // 200 + (possibly empty) list when none (list semantics, not 404).
        app.MapGet(ApiRoutes.Outbox.DeadLetter, async (
            IOutboxQuery query,
            int page = Paging.DefaultPage,
            int pageSize = Paging.DefaultPageSize,
            CancellationToken ct = default) =>
        {
            if (!Paging.IsValid(page, pageSize))
            {
                return Results.Problem(
                    statusCode: StatusCodes.Status400BadRequest,
                    title: "validation_failed",
                    extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });
            }

            var result = await query.GetDeadLetterAsync(page, pageSize, ct);
            return Results.Ok(result);
        })
        // PLT-022: explicit perm:* policy — real check via IPermissionResolver.
        .RequireAuthorization(SupplyForgeAuthorization.OutboxReadPolicy);

        // E2: manual dead-letter retry. Retry is the durable operation
        // (single conditional UPDATE on IntegrationsDbContext). Audit is
        // attempted only after a successful retry; retry and audit are NOT
        // atomic — an audit failure is logged but does not undo the retry
        // or change the successful 200 response (§2.2).
        app.MapPost(ApiRoutes.Outbox.Retry, async (
            [FromRoute] Guid id,
            HttpContext http,
            OutboxDispatcher dispatcher,
            IAuditWriter audit,
            IOutboxQuery query,
            ILoggerFactory loggerFactory,
            CancellationToken ct) =>
        {
            if (!PrincipalSubject.TryGetUserId(http.User, out var actorId))
            {
                return Results.Forbid();
            }

            var retried = await dispatcher.RetryDeadLetterAsync(id, ct);
            if (!retried)
            {
                // Row was not DeadLetter (already retried, or does not exist):
                // 404, no audit (§2.2 scenario 2/3).
                return Results.NotFound();
            }

            // Audit metadata: EventType and BranchId do not change on retry.
            var metadata = await query.GetOutboxMessageMetadataAsync(id, ct);
            if (metadata is not null)
            {
                var details = JsonSerializer.Serialize(new
                {
                    messageId = id,
                    eventType = metadata.Value.EventType,
                    statusTransition = "DeadLetter -> Pending"
                });
                try
                {
                    await audit.WriteAsync(
                        "user", actorId.ToString(), "outbox.retry",
                        "OutboxMessage", id.ToString(), metadata.Value.BranchId,
                        details, ct);
                }
                catch (Exception ex)
                {
                    // Audit failure must not undo the durable retry or fail the
                    // response. Log with non-sensitive identifying context only.
                    var logger = loggerFactory.CreateLogger("SupplyForge.Host.Endpoints.OutboxEndpoints");
                    logger.LogError(ex,
                        "Outbox retry audit write failed for message {MessageId} ({EventType}). Retry succeeded; audit not atomic.", id, metadata.Value.EventType);
                }
            }

            return Results.Ok(new { id, status = "Pending" });
        })
        // PLT-022: explicit perm:* policy — real check via IPermissionResolver.
        .RequireAuthorization(SupplyForgeAuthorization.OutboxRetryPolicy);

        return app;
    }
}
