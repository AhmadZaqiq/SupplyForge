namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// Read-only packing slip data (FUL-022). Contains only packing/dispatch data;
/// no financial or invoice information (FUL-035).
/// </summary>
public sealed record PackingSlipDto(
    Guid DispatchId,
    string DispatchNumber,
    DateTimeOffset DispatchedAt,
    string Status,
    Guid? CustomerId,
    string? CustomerCode,
    string? CustomerName,
    Guid SalesOrderId,
    string? SalesOrderNumber,
    Guid WarehouseId,
    string? WarehouseCode,
    string? WarehouseName,
    Guid? CarrierId,
    string? CarrierCode,
    string? CarrierName,
    string? TrackingNumber,
    Guid? DispatchedByUserId,
    IReadOnlyList<PackingSlipLineDto> Lines,
    IReadOnlyList<PackingSlipPackageDto> Packages);

/// <summary>
/// One dispatched product line on a packing slip (FUL-022).
/// Shows only quantities actually dispatched (partial dispatch supported, FUL-033).
/// </summary>
public sealed record PackingSlipLineDto(
    Guid SalesOrderLineId,
    Guid ProductId,
    string? ProductCode,
    string? ProductName,
    decimal Qty);

/// <summary>
/// One packed package on file for the fulfillment order (FUL-021/FUL-022).
/// Package quantities are packing records; the dispatch lines above are the
/// quantities shipped on this dispatch.
/// </summary>
public sealed record PackingSlipPackageDto(
    Guid Id,
    string Code,
    decimal? WeightKg,
    decimal? LengthCm,
    decimal? WidthCm,
    decimal? HeightCm,
    DateTimeOffset CreatedAt,
    IReadOnlyList<PackingSlipPackageLineDto> Lines);

/// <summary>
/// One packed product line inside a <see cref="PackingSlipPackageDto"/> (FUL-021).
/// </summary>
public sealed record PackingSlipPackageLineDto(
    Guid SalesOrderLineId,
    Guid ProductId,
    string? ProductCode,
    string? ProductName,
    decimal Qty);