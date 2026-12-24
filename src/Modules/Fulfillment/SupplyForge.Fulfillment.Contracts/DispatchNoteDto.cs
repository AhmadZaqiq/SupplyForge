namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// Read-only dispatch note data transfer object (FUL-034).
/// Contains only the data needed to render a dispatch note; no financial
/// or invoice information (FUL-035).
/// </summary>
public sealed record DispatchNoteDto(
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
    IReadOnlyList<DispatchNoteLineDto> Lines);

/// <summary>
/// One dispatched product line on a dispatch note (FUL-034).
/// Shows only quantities actually dispatched (partial dispatch supported).
/// </summary>
public sealed record DispatchNoteLineDto(
    Guid SalesOrderLineId,
    Guid ProductId,
    string? ProductCode,
    string? ProductName,
    decimal Qty);
