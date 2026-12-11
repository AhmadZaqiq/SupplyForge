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
    /// Returns all shipments of a Sales Order in the caller's branch scope,
    /// oldest dispatch first (multiple shipments per order are allowed, SHP-010).
    /// </summary>
    Task<IReadOnlyList<ShipmentDto>> GetShipmentsBySalesOrderAsync(
        Guid salesOrderId,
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
