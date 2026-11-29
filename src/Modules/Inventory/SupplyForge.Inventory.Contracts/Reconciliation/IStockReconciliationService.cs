namespace SupplyForge.Inventory.Contracts.Reconciliation;

/// <summary>
/// Query contract for stock reconciliation (INV-011).
/// </summary>
public interface IStockReconciliationService
{
    /// <summary>
    /// Reconciles StockBalance against StockMovement sums. Read-only diagnostic.
    /// </summary>
    Task<StockReconciliationReport> ReconcileAsync(CancellationToken cancellationToken = default);
}
