using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.PlatformCore.Contracts.Security;

using SupplyForge.Fulfillment.Contracts;

namespace SupplyForge.Host.Endpoints;

/// <summary>
/// A4 Fulfillment P1 HTTP surface (FUL-001…040): thin mapping over
/// <see cref="FulfillmentService"/> / <see cref="IFulfillmentQuery"/> — no
/// business logic here; ordering, transactions, idempotency and branch
/// isolation live in the service (MOD-12, BRN-011…014).
///
/// Agent defaults (owner review):
/// - Every POST requires an <c>Idempotency-Key</c> header; missing/blank → 400.
/// - <see cref="BranchNotFoundException"/> → 404 (out-of-scope reads and
///   commands report not-found, BRN-012); <see cref="BranchAccessDeniedException"/>
///   → 403 (BRN-013); other service rule violations
///   (<see cref="InvalidOperationException"/>) → 409 with the service detail.
/// - Permissions: reads → fulfillment.read; create/claim/pick/return/cancel →
///   fulfillment.pick.execute; pack/ready/dispatch →
///   fulfillment.dispatch.execute (Company Administrator only, see
///   FulfillmentSeed).
/// </summary>
public static class FulfillmentEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    public static IEndpointRouteBuilder MapFulfillmentEndpoints(this IEndpointRouteBuilder app)
    {
        // FUL-001: create one fulfillment order per warehouse from a confirmed
        // Sales Order. Idempotent by key: a replay returns the existing ids.
        app.MapPost(ApiRoutes.Fulfillment.FromSalesOrder, async (
            [FromBody] CreateFromSalesOrderRequest request,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var ids = await service.CreateFromSalesOrderAsync(request.SalesOrderId, key, ct);
                return Results.Ok(new { fulfillmentOrderIds = ids });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentPickExecutePolicy);

        // FUL-001/FUL-010: read one order with its pick list; out-of-scope or
        // unknown id → 404 (BRN-011/012 query-filter fail-closed).
        app.MapGet(ApiRoutes.Fulfillment.GetById, async (
            [FromRoute] Guid id,
            IFulfillmentQuery query,
            CancellationToken ct) =>
        {
            var order = await query.GetOrderAsync(id, ct);
            return order is null
                ? NotFound()
                : Results.Ok(order);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentReadPolicy);

        // FUL-001: list fulfillment orders for a Sales Order (possibly empty).
        app.MapGet(ApiRoutes.Fulfillment.BySalesOrder, async (
            [FromRoute] Guid salesOrderId,
            IFulfillmentQuery query,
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

            var result = await query.GetOrdersBySalesOrderAsync(salesOrderId, page, pageSize, ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentReadPolicy);

        // FUL-011: claim a pending order (Pending→Released).
        app.MapPost(ApiRoutes.Fulfillment.Claim, async (
            [FromRoute] Guid id,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.ClaimAsync(id, key, ct);
                return Results.Ok(new { fulfillmentOrderId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentPickExecutePolicy);

        // FUL-012…014: confirm a pick (scan checks + short-pick reason when
        // supplied); the first confirm advances the Sales Order (SAL-031).
        app.MapPost(ApiRoutes.Fulfillment.PickConfirmations, async (
            [FromRoute] Guid id,
            [FromBody] ConfirmPickRequest request,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.ConfirmPickAsync(
                    id,
                    request.FulfillmentLineId,
                    request.QtyPicked,
                    request.ShortReason,
                    key,
                    request.ScannedProductId,
                    request.ScannedLocationId,
                    ct);
                return Results.Ok(new
                {
                    fulfillmentOrderId = id,
                    fulfillmentLineId = request.FulfillmentLineId,
                });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentPickExecutePolicy);

        // FUL-040: return picked goods Staging→Storage for one line.
        app.MapPost(ApiRoutes.Fulfillment.ReturnPicked, async (
            [FromRoute] Guid id,
            [FromRoute] Guid lineId,
            [FromBody] ReturnPickedRequest request,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.ReturnPickedAsync(id, lineId, request.Qty, key, ct);
                return Results.Ok(new { fulfillmentOrderId = id, fulfillmentLineId = lineId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentPickExecutePolicy);

        // FUL-020/FUL-021: create a package from picked goods.
        app.MapPost(ApiRoutes.Fulfillment.Packages, async (
            [FromRoute] Guid id,
            [FromBody] CreatePackageRequest request,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var lines = (request.Lines ?? [])
                    .Select(l => new FulfillmentService.PackageLineInput(l.SalesOrderLineId, l.Qty))
                    .ToList();
                var packageId = await service.CreatePackageAsync(
                    id, lines, key, request.Code, request.WeightKg,
                    request.LengthCm, request.WidthCm, request.HeightCm, ct);
                return Results.Created(
                    $"/api/v1/fulfillment/{id}/packages/{packageId}",
                    new { packageId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentDispatchExecutePolicy);

        // FUL-002: mark a fully packed order ready for dispatch.
        app.MapPost(ApiRoutes.Fulfillment.ReadyForDispatch, async (
            [FromRoute] Guid id,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.MarkReadyForDispatchAsync(id, key, ct);
                return Results.Ok(new { fulfillmentOrderId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentDispatchExecutePolicy);

        // FUL-030…035: dispatch (TXN1 — consume picked, Sales status advance,
        // ShipmentDispatched outbox; FUL-032). Lines null = dispatch all
        // packed-undispatched (FUL-033 partial dispatch otherwise).
        app.MapPost(ApiRoutes.Fulfillment.Dispatch, async (
            [FromRoute] Guid id,
            [FromBody] DispatchRequest request,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var lines = request.Lines?
                    .Select(l => new FulfillmentService.DispatchLineInput(l.SalesOrderLineId, l.Qty))
                    .ToList();
                var dispatchId = await service.DispatchAsync(
                    id, lines, key, request.CarrierId, request.TrackingNumber, ct);
                return Results.Ok(new { dispatchId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentDispatchExecutePolicy);

        // FUL-034: dispatch note HTML (read-only). Returns text/html.
        app.MapGet(ApiRoutes.Fulfillment.DispatchNote, async (
            [FromRoute] Guid id,
            IDispatchQuery dispatchQuery,
            CancellationToken ct) =>
        {
            var dto = await dispatchQuery.GetDispatchAsync(id, ct);
            if (dto is null)
            {
                return NotFound();
            }

            var html = DispatchNoteRenderer.Render(dto);
            return Results.Text(html, "text/html; charset=utf-8");
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentReadPolicy);

        // FUL-022: packing slip HTML (read-only). Returns text/html.
        app.MapGet(ApiRoutes.Fulfillment.PackingSlip, async (
            [FromRoute] Guid id,
            IDispatchQuery dispatchQuery,
            CancellationToken ct) =>
        {
            var dto = await dispatchQuery.GetPackingSlipAsync(id, ct);
            if (dto is null)
            {
                return NotFound();
            }

            var html = PackingSlipRenderer.Render(dto);
            return Results.Text(html, "text/html; charset=utf-8");
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentReadPolicy);

        // FUL-040: cancel a fulfillment order before dispatch (picked goods
        // return, reservations release; unblocks Sales cancel per SAL-051).
        app.MapPost(ApiRoutes.Fulfillment.Cancel, async (
            [FromRoute] Guid id,
            HttpContext http,
            FulfillmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.CancelOrderAsync(id, key, ct);
                return Results.Ok(new { fulfillmentOrderId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.FulfillmentPickExecutePolicy);

        return app;
    }

    /// <summary>
    /// Maps service failures to the shared ProblemDetails shapes: branch
    /// not-found → 404 (BRN-012), branch access denied → 403 (BRN-013),
    /// domain rule violations → 409 with the service detail. Anything else
    /// propagates to the global middleware (500).
    /// </summary>
    private static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (BranchNotFoundException)
        {
            return NotFound();
        }
        catch (BranchAccessDeniedException)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status403Forbidden,
                title: "forbidden",
                extensions: new Dictionary<string, object?> { ["code"] = "forbidden" });
        }
        catch (ConcurrencyConflictException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "conflict",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "conflict" });
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(
                statusCode: StatusCodes.Status409Conflict,
                title: "conflict",
                detail: ex.Message,
                extensions: new Dictionary<string, object?> { ["code"] = "conflict" });
        }
    }

    private static bool TryGetIdempotencyKey(HttpContext http, out string key)
    {
        key = http.Request.Headers[IdempotencyKeyHeader].FirstOrDefault() ?? string.Empty;
        return !string.IsNullOrWhiteSpace(key);
    }

    private static IResult MissingIdempotencyKey() => Results.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "validation_failed",
        detail: "An Idempotency-Key header is required for fulfillment commands.",
        extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });

    private static IResult NotFound() => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "not_found",
        extensions: new Dictionary<string, object?> { ["code"] = "not_found" });
}

/// <summary>FUL-001: create-from-sales-order request body.</summary>
public sealed record CreateFromSalesOrderRequest(Guid SalesOrderId);

/// <summary>FUL-012…014: pick-confirmation request body (scans optional).</summary>
public sealed record ConfirmPickRequest(
    Guid FulfillmentLineId,
    decimal QtyPicked,
    string? ShortReason,
    Guid? ScannedProductId = null,
    Guid? ScannedLocationId = null);

/// <summary>FUL-040: picked-return request body.</summary>
public sealed record ReturnPickedRequest(decimal Qty);

/// <summary>One packaged content row (FUL-021).</summary>
public sealed record PackageLineRequest(Guid SalesOrderLineId, decimal Qty);

/// <summary>FUL-020/FUL-021: package-create request body.</summary>
public sealed record CreatePackageRequest(
    IReadOnlyList<PackageLineRequest>? Lines,
    string? Code = null,
    decimal? WeightKg = null,
    decimal? LengthCm = null,
    decimal? WidthCm = null,
    decimal? HeightCm = null);

/// <summary>One dispatched quantity (FUL-033 partial dispatch).</summary>
public sealed record DispatchLineRequest(Guid SalesOrderLineId, decimal Qty);

/// <summary>FUL-030…035: dispatch request body; Lines null dispatches all packed-undispatched.</summary>
public sealed record DispatchRequest(
    IReadOnlyList<DispatchLineRequest>? Lines = null,
    Guid? CarrierId = null,
    string? TrackingNumber = null);
