namespace SupplyForge.Reporting.Contracts;

/// <summary>
/// Read model: per-balance stock level and value. Keyed by
/// (ProductId, WarehouseId, LocationId) — no BranchId in the key, but
/// BranchId carried as a column for per-branch aggregation.
/// </summary>
public sealed record StockLevelDto(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    decimal OnHand,
    decimal Reserved,
    decimal AvgCost,
    decimal StockValue,
    int StockBalanceVersion,
    int ProductCostVersion);

/// <summary>
/// Read model: movement history entry. Ordered by OccurredAt DESC, MovementId DESC.
/// </summary>
public sealed record StockMovementHistoryDto(
    Guid MovementId,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid BranchId,
    string MovementType,
    decimal Qty,
    decimal UnitCost,
    DateTimeOffset OccurredAt,
    string? SourceDocumentType,
    Guid? SourceDocumentId);

/// <summary>
/// Read model: last-updated watermark for report freshness (RPT-001).
/// </summary>
public sealed record ReportMetadataDto(
    string ReportName,
    DateTimeOffset LastUpdatedAt);

/// <summary>
/// Read model: per-dispatch invoice generation failure count (RPT-006).
/// FailureCount = unresolved failures (incremented by failure, reset to 0 by success).
/// </summary>
public sealed record InvoiceGenerationSummaryDto(
    Guid DispatchId,
    string Status,
    int FailureCount,
    int LastAttemptNumber,
    Guid BranchId,
    Guid CustomerId);

/// <summary>
/// Read model: executive dashboard summary (RPT-010 subset).
/// StockValue = sum of StockLevel.StockValue per branch.
/// FailureCount = sum of InvoiceGenerationSummary.FailureCount per branch.
/// </summary>
public sealed record ExecutiveDashboardDto(
    Guid BranchId,
    decimal StockValue,
    int FailureCount);

/// <summary>
/// PRC-060: per-PO-line comparison of promised vs actual dates, quantities,
/// and quoted vs invoiced price. Nullable fields are absent until the
/// corresponding receipt/invoice events have been processed.
/// </summary>
public sealed record PurchaseOrderComparisonDto(
    Guid PurchaseOrderId,
    Guid ProductId,
    Guid BranchId,
    decimal OrderedQty,
    decimal ReceivedQty,
    decimal? InvoicedQty,
    DateTimeOffset PromisedDate,
    DateTimeOffset? ActualDate,
    decimal? QuotedPrice,
    decimal? InvoicedPrice);
