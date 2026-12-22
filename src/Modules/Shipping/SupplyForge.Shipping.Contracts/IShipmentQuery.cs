using SupplyForge.Shared;

namespace SupplyForge.Shipping.Contracts;

/// <summary>
/// Read-only query contract for shipments (MOD-2, SHP-010…). Other modules
/// read shipments through this contract instead of referencing the Shipping
/// implementation. Branch isolation is fail-closed (BRN-011…014): out-of-scope
/// shipments are invisible (null / omitted), never an access error.
/// </summary>
public interface IShipmentQuery
{
    /// <summary>Returns the shipment with its lines, or null (unknown or out of scope).</summary>
    Task<ShipmentDto?> GetShipmentAsync(
        Guid shipmentId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of a Sales Order's shipments in the caller's branch
    /// scope, oldest dispatch first (multiple shipments per order are
    /// allowed, SHP-010), with the pre-paging total (NFR-023 / PLT-076).
    /// 1-based page, default 20, max 100; out-of-bounds throws
    /// <see cref="ArgumentOutOfRangeException"/> (endpoint → 400).
    /// </summary>
    Task<PagedResult<ShipmentDto>> GetShipmentsBySalesOrderAsync(
        Guid salesOrderId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns one page of a shipment's tracking timeline (SHP-020), oldest
    /// event first, with the pre-paging total (NFR-023 / PLT-076). Empty
    /// when the shipment is unknown/out of scope or has no events. 1-based
    /// page, default 20, max 100; out-of-bounds throws
    /// <see cref="ArgumentOutOfRangeException"/> (endpoint → 400).
    /// </summary>
    Task<PagedResult<TrackingEventDto>> GetTimelineAsync(
        Guid shipmentId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns all carrier status mappings (SHP-022), ordered by carrier code
    /// then carrier status code. Company-wide master data.
    /// </summary>
    Task<IReadOnlyList<CarrierStatusMappingDto>> GetCarrierStatusMappingsAsync(
        CancellationToken cancellationToken = default);
}

/// <summary>Read-only shipment projection for cross-module reads (SHP-010…014, SHP-030…032).</summary>
public sealed record ShipmentDto(
    Guid Id,
    Guid DispatchId,
    Guid SalesOrderId,
    Guid BranchId,
    Guid CustomerId,
    Guid FulfillmentOrderId,
    Guid? CarrierId,
    string? TrackingNumber,
    string Status,
    DateTimeOffset DispatchedAt,
    DateTimeOffset? ExpectedDeliveryDate,
    decimal? EstimatedCost,
    decimal? ActualCost,
    bool BillToCustomer,
    DateTimeOffset? DeliveredAt,
    string? DeliveryProofName,
    string? DeliveryProofReference,
    string? DeliveryFailureReason,
    DateTimeOffset? NextRetryDate,
    string? ExceptionReason,
    string? CancelReason,
    IReadOnlyList<ShipmentLineDto> Lines);

/// <summary>Read-only shipment line projection (SHP-010).</summary>
public sealed record ShipmentLineDto(
    Guid Id,
    Guid SalesOrderLineId,
    Guid ProductId,
    decimal Qty);

/// <summary>Read-only tracking-event projection (SHP-020), with the common status it mapped to (SHP-022).</summary>
public sealed record TrackingEventDto(
    Guid Id,
    Guid ShipmentId,
    DateTimeOffset OccurredAt,
    string? Location,
    string CarrierCode,
    string CarrierStatusCode,
    string MappedStatus);

/// <summary>Read-only carrier status mapping projection (SHP-022; CarrierCode "*" is the global fallback).</summary>
public sealed record CarrierStatusMappingDto(
    Guid Id,
    string CarrierCode,
    string CarrierStatusCode,
    string CommonStatus);
