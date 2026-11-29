namespace SupplyForge.Inventory.Contracts.Reconciliation;

/// <summary>
/// Report of stock reconciliation (INV-011).
/// Read-only: compares StockBalance.OnHand against SUM(StockMovement.Qty) per key.
/// </summary>
public record StockReconciliationDiscrepancy(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    decimal ActualOnHand,
    decimal ExpectedOnHand,
    decimal Difference,
    string DiscrepancyType);

/// <summary>
/// Full reconciliation report.
/// </summary>
public record StockReconciliationReport(
    DateTimeOffset GeneratedAt,
    int TotalStockKeysChecked,
    int DiscrepancyCount,
    IReadOnlyList<StockReconciliationDiscrepancy> Discrepancies);

