using Microsoft.EntityFrameworkCore;
using SupplyForge.Inventory.Contracts.Reconciliation;
using SupplyForge.Inventory.Infrastructure.Data;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Read-only stock reconciliation service (INV-011).
/// Compares StockBalance.OnHand against SUM(StockMovement.Qty) per (ProductId, WarehouseId, LocationId).
/// Never modifies inventory; reports discrepancies only.
/// </summary>
/// <remarks>
/// Consistency limitations: no snapshot isolation is configured anywhere in the codebase;
/// the default SQL Server isolation is READ COMMITTED. The discrepancy query and the
/// TotalStockKeysChecked count query are separate round trips that may observe different
/// database states under concurrent writes, and a reconciliation running during a posting
/// transaction may observe a transient mismatch. This report is a point-in-time diagnostic,
/// not a consistency guarantee. No locking hints are used so the write path is not blocked.
/// </remarks>
public sealed class StockReconciliationService : IStockReconciliationService
{
    private readonly InventoryDbContext _db;

    public StockReconciliationService(InventoryDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Internal projection type for the raw SQL result. Column order in the SQL
    /// SELECT must exactly match the constructor parameter order below; reordering
    /// SQL columns without updating this record (or vice versa) will cause EF Core
    /// column-binding failures at runtime.
    /// </summary>
    private sealed record StockReconciliationSqlRow(
        Guid ProductId,
        Guid WarehouseId,
        Guid LocationId,
        decimal ActualOnHand,
        decimal ExpectedOnHand,
        decimal Difference,
        int BalanceExists,
        int MovementExists);

    public async Task<StockReconciliationReport> ReconcileAsync(CancellationToken cancellationToken = default)
    {
        const string discrepancySql = @"
SELECT
    COALESCE(b.ProductId, m.ProductId) AS ProductId,
    COALESCE(b.WarehouseId, m.WarehouseId) AS WarehouseId,
    COALESCE(b.LocationId, m.LocationId) AS LocationId,
    ISNULL(b.OnHand, 0) AS ActualOnHand,
    ISNULL(m.MovementSum, 0) AS ExpectedOnHand,
    ISNULL(b.OnHand, 0) - ISNULL(m.MovementSum, 0) AS Difference,
    CASE WHEN b.ProductId IS NOT NULL THEN 1 ELSE 0 END AS BalanceExists,
    CASE WHEN m.ProductId IS NOT NULL THEN 1 ELSE 0 END AS MovementExists
FROM inventory.StockBalance b
FULL OUTER JOIN (
    SELECT ProductId, WarehouseId, LocationId, SUM(Qty) AS MovementSum
    FROM inventory.StockMovement
    GROUP BY ProductId, WarehouseId, LocationId
) m ON b.ProductId = m.ProductId
   AND b.WarehouseId = m.WarehouseId
   AND b.LocationId = m.LocationId
WHERE ISNULL(b.OnHand, 0) <> ISNULL(m.MovementSum, 0)
   OR b.ProductId IS NULL
   OR m.ProductId IS NULL";

        var rows = await _db.Database
            .SqlQueryRaw<StockReconciliationSqlRow>(discrepancySql)
            .ToListAsync(cancellationToken);

        var discrepancies = rows.Select(r => new StockReconciliationDiscrepancy(
            r.ProductId,
            r.WarehouseId,
            r.LocationId,
            r.ActualOnHand,
            r.ExpectedOnHand,
            r.Difference,
            r.BalanceExists == 1 && r.MovementExists == 1
                ? "BalanceMismatch"
                : r.BalanceExists == 1 && r.MovementExists == 0
                    ? "OrphanedBalance"
                    : "OrphanedMovements")).ToList();

        const string countSql = @"
SELECT COUNT(*) AS Value FROM (
    SELECT ProductId, WarehouseId, LocationId FROM inventory.StockBalance
    UNION
    SELECT ProductId, WarehouseId, LocationId FROM inventory.StockMovement
) t";

        var total = await _db.Database
            .SqlQueryRaw<int>(countSql)
            .SingleAsync(cancellationToken);

        return new StockReconciliationReport(
            DateTimeOffset.UtcNow,
            total,
            discrepancies.Count,
            discrepancies);
    }
}
