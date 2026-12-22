namespace SupplyForge.Reporting.Contracts;

/// <summary>
/// Full-state snapshot of a StockBalance aggregate, published by Inventory on
/// every committed stock mutation (M1…M7). Self-consistent: StockValue =
/// OnHand × AvgCost from the same event.
/// </summary>
public sealed record StockBalanceStateV1(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    decimal OnHand,
    decimal Reserved,
    decimal AvgCost,
    int ProductCostVersion,
    int StockBalanceVersion);

/// <summary>
/// Full-state snapshot of a ProductCost aggregate, published by Inventory on
/// every committed WAC mutation (M1). Independent version stream from
/// StockBalanceVersion.
/// </summary>
public sealed record ProductCostStateV1(
    Guid ProductId,
    Guid WarehouseId,
    Guid BranchId,
    decimal AvgCost,
    decimal QtyOnHand,
    int ProductCostVersion);

/// <summary>
/// Stock movement posted event, published by Inventory on every committed
/// StockMovement insert (M1). Carries movement history for RPT-020.
/// </summary>
public sealed record StockMovementPostedV1(
    Guid MovementId,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    string MovementType,
    decimal Qty,
    decimal UnitCost,
    DateTimeOffset CreatedAt,
    string? SourceDocumentType,
    Guid? SourceDocumentId,
    string? CorrelationId);

/// <summary>
/// Bootstrap snapshot event, published per aggregate during initial reporting
/// bootstrap (D1(a)). Carries current state + Version; applied only if
/// Version > stored version (idempotent).
/// </summary>
public sealed record StockSnapshotPostedV1(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    decimal OnHand,
    decimal Reserved,
    decimal AvgCost,
    int ProductCostVersion,
    int StockBalanceVersion);

/// <summary>
/// Invoice generation failure event, published by Finance when invoice
/// generation fails (RPT-006). Carries AttemptNumber for ordering.
/// </summary>
public sealed record InvoiceGenerationFailedV1(
    Guid DispatchId,
    Guid CustomerId,
    Guid BranchId,
    int AttemptNumber,
    string? Error);

/// <summary>
/// Invoice issued event (enriched with AttemptNumber for RPT-006 ordering).
/// </summary>
public sealed record InvoiceIssuedV1(
    Guid CustomerInvoiceId,
    string InvoiceNumber,
    Guid DispatchId,
    Guid SalesOrderId,
    Guid BranchId,
    Guid CustomerId,
    decimal TotalAmount,
    int AttemptNumber);
