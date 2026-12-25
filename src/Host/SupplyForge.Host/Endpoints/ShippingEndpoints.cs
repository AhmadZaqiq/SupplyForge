using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using SupplyForge.Host.Api;
using SupplyForge.Host.Authorization;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Contracts;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;

using SupplyForge.Shipping.Contracts;

namespace SupplyForge.Host.Endpoints;

/// <summary>
/// SHIP-1 Shipping P1 HTTP surface (SHP-001, SHP-010…032): thin mapping over
/// <see cref="CarrierService"/> / <see cref="ShipmentService"/> /
/// <see cref="IShipmentQuery"/> — no business logic here; ordering,
/// transactions, idempotency and branch isolation live in the services
/// (MOD-12, BRN-011…014).
///
/// Agent defaults (owner review):
/// - Every POST requires an <c>Idempotency-Key</c> header; missing/blank → 400.
/// - <see cref="BranchNotFoundException"/> → 404 (BRN-012);
///   <see cref="BranchAccessDeniedException"/> → 403 (BRN-013);
///   <see cref="ArgumentException"/> → 400 validation_failed;
///   other service rule violations (<see cref="InvalidOperationException"/>)
///   → 409 with the service detail.
/// - Permissions: reads → shipping.shipment.read; lifecycle commands →
///   shipping.shipment.manage; carrier writes → shipping.carrier.manage
///   (Company Administrator only, see ShippingSeed).
/// - Shipment creation (SHP-010) has no endpoint: it is consumer-driven from
///   the Fulfillment dispatch outbox event.
/// </summary>
public static class ShippingEndpoints
{
    private const string IdempotencyKeyHeader = "Idempotency-Key";

    public static IEndpointRouteBuilder MapShippingEndpoints(this IEndpointRouteBuilder app)
    {
        // SHP-001: carrier master writes (service also enforces the permission).
        app.MapPost(ApiRoutes.Shipping.CreateCarrier, async (
            [FromBody] CreateCarrierRequest request,
            HttpContext http,
            CarrierService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var carrierId = await service.CreateAsync(
                    new CreateCarrierCommand(
                        request.Name, request.Code, request.ServiceLevels,
                        request.ContactName, request.ContactPhone,
                        request.ContactEmail, request.TrackingUrlPattern),
                    key, ct);
                return Results.Created(
                    $"/api/v1/shipping/carriers/{carrierId}",
                    new { carrierId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingCarrierManagePolicy);

        app.MapPut(ApiRoutes.Shipping.UpdateCarrier, async (
            [FromRoute] Guid id,
            [FromBody] UpdateCarrierRequest request,
            HttpContext http,
            CarrierService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.UpdateAsync(
                    id,
                    new UpdateCarrierCommand(
                        request.Name, request.ServiceLevels, request.ContactName,
                        request.ContactPhone, request.ContactEmail,
                        request.TrackingUrlPattern, request.IsActive),
                    key, ct);
                return Results.Ok(new { carrierId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingCarrierManagePolicy);

        app.MapGet(ApiRoutes.Shipping.GetCarrier, async (
            [FromRoute] Guid id,
            ICarrierQuery query,
            CancellationToken ct) =>
        {
            var carrier = await query.GetCarrierAsync(id, ct);
            return carrier is null
                ? NotFound()
                : Results.Ok(carrier);
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentReadPolicy);

        // SHP-010: shipment reads (branch-filtered; out-of-scope → 404/empty).
        app.MapGet(ApiRoutes.Shipping.GetShipment, async (
            [FromRoute] Guid id,
            IShipmentQuery query,
            CancellationToken ct) =>
        {
            var shipment = await query.GetShipmentAsync(id, ct);
            return shipment is null
                ? NotFound()
                : Results.Ok(shipment);
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentReadPolicy);

        app.MapGet(ApiRoutes.Shipping.BySalesOrder, async (
            [FromRoute] Guid salesOrderId,
            IShipmentQuery query,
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

            var result = await query.GetShipmentsBySalesOrderAsync(salesOrderId, page, pageSize, ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentReadPolicy);

        // SHP-020: tracking timeline (oldest first).
        app.MapGet(ApiRoutes.Shipping.Timeline, async (
            [FromRoute] Guid id,
            IShipmentQuery query,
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

            var result = await query.GetTimelineAsync(id, page, pageSize, ct);
            return Results.Ok(result);
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentReadPolicy);

        // SHP-011: manual tracking number / expected delivery date.
        app.MapPost(ApiRoutes.Shipping.SetTrackingNumber, async (
            [FromRoute] Guid id,
            [FromBody] SetTrackingNumberRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.SetTrackingNumberAsync(
                    id, request.TrackingNumber, request.ExpectedDeliveryDate, key, ct);
                return Results.Ok(new { shipmentId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-020…022: record one manual tracking event (idempotent by tuple).
        app.MapPost(ApiRoutes.Shipping.RecordTrackingEvent, async (
            [FromRoute] Guid id,
            [FromBody] RecordTrackingEventRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                var eventId = await service.RecordTrackingEventAsync(
                    id, request.OccurredAt, request.Location,
                    request.CarrierCode, request.CarrierStatusCode, ct);
                return Results.Ok(new { shipmentId = id, trackingEventId = eventId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-030/031: confirm delivery with proof.
        app.MapPost(ApiRoutes.Shipping.ConfirmDelivery, async (
            [FromRoute] Guid id,
            [FromBody] ConfirmDeliveryRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.ConfirmDeliveryAsync(
                    id, request.ProofName, request.DeliveredAt, request.ProofReference, key, ct);
                return Results.Ok(new { shipmentId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-032: failed delivery (retry date or return).
        app.MapPost(ApiRoutes.Shipping.DeliveryFailure, async (
            [FromRoute] Guid id,
            [FromBody] DeliveryFailureRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.RecordDeliveryFailureAsync(
                    id, request.Reason, request.RetryDate, request.MarkedReturned, key, ct);
                return Results.Ok(new { shipmentId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-014: cancel before pickup.
        app.MapPost(ApiRoutes.Shipping.CancelShipment, async (
            [FromRoute] Guid id,
            [FromBody] CancelShipmentRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.CancelShipmentAsync(id, request.Reason, key, ct);
                return Results.Ok(new { shipmentId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-013: estimated/actual shipping cost + bill-customer flag.
        app.MapPost(ApiRoutes.Shipping.SetShippingCost, async (
            [FromRoute] Guid id,
            [FromBody] SetShippingCostRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            return await Guard(async () =>
            {
                await service.SetShippingCostAsync(
                    id, request.EstimatedCost, request.ActualCost, request.BillToCustomer, key, ct);
                return Results.Ok(new { shipmentId = id });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-023: overdue-exception sweep (state-transition idempotent).
        app.MapPost(ApiRoutes.Shipping.DetectOverdue, async (
            [FromBody] DetectOverdueRequest? request,
            ShipmentService service,
            CancellationToken ct) =>
        {
            return await Guard(async () =>
            {
                var flagged = await service.DetectOverdueExceptionsAsync(request?.AsOf, ct);
                return Results.Ok(new { flagged });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        // SHP-022: mapping table reads/writes.
        app.MapGet(ApiRoutes.Shipping.CarrierStatusMappings, async (
            IShipmentQuery query,
            CancellationToken ct) =>
        {
            var mappings = await query.GetCarrierStatusMappingsAsync(ct);
            return Results.Ok(mappings);
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentReadPolicy);

        app.MapPost(ApiRoutes.Shipping.UpsertCarrierStatusMapping, async (
            [FromBody] UpsertMappingRequest request,
            HttpContext http,
            ShipmentService service,
            CancellationToken ct) =>
        {
            if (!TryGetIdempotencyKey(http, out var key))
            {
                return MissingIdempotencyKey();
            }

            if (!Enum.TryParse<ShipmentStatus>(request.CommonStatus, ignoreCase: true, out var commonStatus) ||
                !Enum.IsDefined(commonStatus))
            {
                return ValidationFailed($"Unknown shipment status '{request.CommonStatus}' (SHP-022).");
            }

            return await Guard(async () =>
            {
                var mappingId = await service.UpsertCarrierStatusMappingAsync(
                    request.CarrierCode, request.CarrierStatusCode, commonStatus, key, ct);
                return Results.Ok(new { carrierStatusMappingId = mappingId });
            });
        })
        .RequireAuthorization(SupplyForgeAuthorization.ShippingShipmentManagePolicy);

        return app;
    }

    /// <summary>
    /// Maps service failures to the shared ProblemDetails shapes: branch
    /// not-found → 404 (BRN-012), branch access denied → 403 (BRN-013),
    /// malformed input → 400, domain rule violations → 409 with detail.
    /// Anything else propagates to the global middleware (500).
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
        catch (ArgumentException ex)
        {
            return ValidationFailed(ex.Message);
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

    private static IResult MissingIdempotencyKey() =>
        ValidationFailed("An Idempotency-Key header is required for shipping commands.");

    private static IResult ValidationFailed(string detail) => Results.Problem(
        statusCode: StatusCodes.Status400BadRequest,
        title: "validation_failed",
        detail: detail,
        extensions: new Dictionary<string, object?> { ["code"] = "validation_failed" });

    private static IResult NotFound() => Results.Problem(
        statusCode: StatusCodes.Status404NotFound,
        title: "not_found",
        extensions: new Dictionary<string, object?> { ["code"] = "not_found" });
}

/// <summary>SHP-001: carrier-create request body.</summary>
public sealed record CreateCarrierRequest(
    string Name,
    string Code,
    string? ServiceLevels = null,
    string? ContactName = null,
    string? ContactPhone = null,
    string? ContactEmail = null,
    string? TrackingUrlPattern = null);

/// <summary>SHP-001: carrier-update request body (code immutable).</summary>
public sealed record UpdateCarrierRequest(
    string Name,
    string? ServiceLevels = null,
    string? ContactName = null,
    string? ContactPhone = null,
    string? ContactEmail = null,
    string? TrackingUrlPattern = null,
    bool IsActive = true);

/// <summary>SHP-011: manual tracking-number request body.</summary>
public sealed record SetTrackingNumberRequest(string TrackingNumber, DateTimeOffset? ExpectedDeliveryDate = null);

/// <summary>SHP-020…022: manual tracking-event request body.</summary>
public sealed record RecordTrackingEventRequest(
    DateTimeOffset OccurredAt,
    string CarrierCode,
    string CarrierStatusCode,
    string? Location = null);

/// <summary>SHP-030: delivery-confirmation request body (proof required).</summary>
public sealed record ConfirmDeliveryRequest(string ProofName, DateTimeOffset DeliveredAt, string ProofReference);

/// <summary>SHP-032: failed-delivery request body (retry date XOR return).</summary>
public sealed record DeliveryFailureRequest(string Reason, DateTimeOffset? RetryDate = null, bool MarkedReturned = false);

/// <summary>SHP-014: cancel request body.</summary>
public sealed record CancelShipmentRequest(string? Reason = null);

/// <summary>SHP-013: shipping-cost request body (null cost = unchanged).</summary>
public sealed record SetShippingCostRequest(decimal? EstimatedCost = null, decimal? ActualCost = null, bool BillToCustomer = false);

/// <summary>SHP-023: overdue-sweep request body (optional; AsOf defaults to now).</summary>
public sealed record DetectOverdueRequest(DateTimeOffset? AsOf = null);

/// <summary>SHP-022: carrier status mapping upsert body (CommonStatus is the enum name).</summary>
public sealed record UpsertMappingRequest(string CarrierCode, string CarrierStatusCode, string CommonStatus);
