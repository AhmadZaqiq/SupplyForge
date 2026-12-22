using SupplyForge.Shared;

namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// Fulfillment order read DTO (FUL-001/FUL-002). Lines are the pick list in
/// path order (FUL-010).
/// </summary>
public sealed record FulfillmentOrderDto(
    Guid Id,
    Guid SalesOrderId,
    Guid BranchId,
    Guid WarehouseId,
    string Status,
    DateTimeOffset? RequestedDelivery,
    Guid? AssignedUserId,
    bool IsLate,
    IReadOnlyList<FulfillmentLineDto> Lines);

/// <summary>
/// One pick-list line (FUL-010…014): reserved quantity at a storage location
/// plus pick/short progress against it.
/// </summary>
public sealed record FulfillmentLineDto(
    Guid Id,
    Guid SalesOrderLineId,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    string LocationCode,
    decimal QtyReserved,
    decimal QtyPicked,
    decimal QtyShort,
    string? ShortReason);

/// <summary>
/// Package content row (FUL-021): goods packed per Sales Order line.
/// </summary>
public sealed record PackageLineDto(
    Guid SalesOrderLineId,
    Guid ProductId,
    decimal Qty);

/// <summary>
/// Package read DTO (FUL-021/FUL-022): id, weights/dimensions and contents.
/// </summary>
public sealed record PackageDto(
    Guid Id,
    Guid FulfillmentOrderId,
    string Code,
    decimal? WeightKg,
    decimal? LengthCm,
    decimal? WidthCm,
    decimal? HeightCm,
    IReadOnlyList<PackageLineDto> Lines);

/// <summary>
/// Fulfillment read contract (MOD-2). Branch scope is enforced here:
/// out-of-scope orders read as not found (BRN-011). Sales also reads
/// picking-started state through this contract for the SAL-051 guard.
/// </summary>
public interface IFulfillmentQuery
{
    Task<FulfillmentOrderDto?> GetOrderAsync(Guid fulfillmentOrderId, CancellationToken cancellationToken = default);

    Task<PagedResult<FulfillmentOrderDto>> GetOrdersBySalesOrderAsync(
        Guid salesOrderId,
        int page = Paging.DefaultPage,
        int pageSize = Paging.DefaultPageSize,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// True once any picking has started for the Sales Order (order status
    /// Picking/Picked/Packing/Packed/Ready for Dispatch/Dispatched) — Sales
    /// cancel/reduce then needs warehouse confirmation (SAL-051, FUL-040).
    /// </summary>
    Task<bool> HasPickingStartedAsync(Guid salesOrderId, CancellationToken cancellationToken = default);
}
