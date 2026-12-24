namespace SupplyForge.Reporting.Domain;

public class StockLevel
{
    public Guid ProductId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid LocationId { get; set; }
    public Guid BranchId { get; set; }
    public decimal OnHand { get; set; }
    public decimal Reserved { get; set; }
    public decimal AvgCost { get; set; }
    public decimal StockValue { get; set; }
    public int StockBalanceVersion { get; set; }
    public int ProductCostVersion { get; set; }
}

public class StockMovementHistory
{
    public Guid MovementId { get; set; }
    public Guid ProductId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid LocationId { get; set; }
    public Guid BranchId { get; set; }
    public string MovementType { get; set; } = string.Empty;
    public decimal Qty { get; set; }
    public decimal UnitCost { get; set; }
    public DateTimeOffset OccurredAt { get; set; }
    public string? SourceDocumentType { get; set; }
    public Guid? SourceDocumentId { get; set; }
}

public class ReportMetadata
{
    public string ReportName { get; set; } = string.Empty;
    public DateTimeOffset LastUpdatedAt { get; set; }
}

public class InvoiceGenerationSummary
{
    public Guid DispatchId { get; set; }
    public string Status { get; set; } = string.Empty;
    public int FailureCount { get; set; }
    public int LastAttemptNumber { get; set; }
    public Guid BranchId { get; set; }
    public Guid CustomerId { get; set; }
}

public class ExecutiveDashboard
{
    public Guid BranchId { get; set; }
    public decimal StockValue { get; set; }
    public int FailureCount { get; set; }
}

/// <summary>
/// PRC-060: per-PO-line comparison of promised vs actual dates, quantities,
/// and quoted vs invoiced price. Populated from PurchaseOrderSent events;
/// actual date and invoiced price/qty are updated by subsequent receipt and
/// invoice events (nullable until those events arrive).
/// </summary>
public class PurchaseOrderComparison
{
    public Guid PurchaseOrderId { get; set; }
    public Guid ProductId { get; set; }
    public Guid BranchId { get; set; }
    public decimal OrderedQty { get; set; }
    public decimal ReceivedQty { get; set; }
    public decimal? InvoicedQty { get; set; }
    public DateTimeOffset PromisedDate { get; set; }
    public DateTimeOffset? ActualDate { get; set; }
    public decimal? QuotedPrice { get; set; }
    public decimal? InvoicedPrice { get; set; }
}
