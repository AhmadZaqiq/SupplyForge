using Microsoft.EntityFrameworkCore;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Location;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Re-allocates released or newly available stock to the oldest pending demand
/// (D-14 §3a, INV-022/023). This is the single place that drains the Inventory
/// pending-demand (backorder) ledger under the balance <c>HOLDLOCK</c>.
/// <para>
/// The allocator is a <b>pure mutator</b>: it adds/updates <see cref="Reservation"/>
/// and <see cref="Backorder"/> entities and adjusts the <c>StockBalance.Reserved</c>
/// cache on the supplied <see cref="InventoryDbContext"/> but never calls
/// <c>SaveChanges</c> — the caller persists everything in one ambient transaction
/// so the stock change and the allocation commit atomically (D-14 §3a/§4).
/// </para>
/// <para>
/// FIFO (INV-022): pending backorders are processed by
/// <c>(Priority, SalesOrderId, SalesOrderLineId)</c> ascending — a total, deterministic
/// order that does not depend on SQL Server lock-acquisition fairness. A backorder that
/// cannot be satisfied (no eligible location or no available stock) is skipped so a
/// newer demand for a different, still-stocked location is not starved.
/// </para>
/// </summary>
public static class BackorderAllocator
{
    /// <summary>
    /// Allocates any available stock at (<paramref name="productId"/>,
    /// <paramref name="warehouseId"/>) to pending backorders, oldest first. Does not
    /// save; the caller must <c>SaveChanges</c> in the same ambient transaction.
    /// </summary>
    public static async Task AllocateAsync(
        InventoryDbContext db,
        ILocationQuery locationQuery,
        Guid productId,
        Guid warehouseId,
        CancellationToken ct = default)
    {
        // Lock every balance for this product+warehouse in sorted ascending order
        // (D-14 sorted-lock protocol) so allocation is serialized against concurrent
        // reservations/receipts on the same key range without inversion deadlocks.
        List<StockBalance> balances = await db.StockBalances
            .FromSqlInterpolated($"SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = {productId} AND WarehouseId = {warehouseId} ORDER BY ProductId, WarehouseId, LocationId")
            .AsTracking()
            .ToListAsync(ct);
        if (balances.Count == 0)
        {
            return;
        }

        var locationInfos = await locationQuery.GetLocationInfosAsync(
            balances.Select(b => b.LocationId).Distinct(), ct);
        List<StockBalance> eligible = balances
            .Where(b => locationInfos.TryGetValue(b.LocationId, out var info)
                && info.Type == LocationTypes.Storage && info.IsActive && !info.IsBlocked)
            .OrderBy(b => b.LocationId)
            .ToList();
        if (eligible.Count == 0)
        {
            return;
        }

        List<Backorder> pending = await db.Backorders
            .Where(b => b.ProductId == productId && b.WarehouseId == warehouseId && b.Status == BackorderStatus.Pending)
            .OrderBy(b => b.Priority).ThenBy(b => b.SalesOrderId).ThenBy(b => b.SalesOrderLineId)
            .AsTracking()
            .ToListAsync(ct);
        // EF identity resolution can substitute a tracked instance whose Status was
        // changed in this same context (e.g. a backorder just cancelled by the caller)
        // for the row the SQL filter matched. Re-apply the Pending filter in memory so a
        // cancelled/fulfilled demand is never allocated to.
        pending = pending.Where(b => b.Status == BackorderStatus.Pending).ToList();

        DateTimeOffset now = DateTimeOffset.UtcNow;
        foreach (Backorder backorder in pending)
        {
            decimal remaining = backorder.Remaining;
            if (remaining <= 0m)
            {
                continue;
            }

            StockBalance? target = backorder.LocationId is Guid requested
                ? eligible.FirstOrDefault(b => b.LocationId == requested)
                : eligible.OrderByDescending(b => b.OnHand - b.Reserved).FirstOrDefault();
            if (target is null)
            {
                continue;
            }

            decimal available = target.OnHand - target.Reserved;
            if (available <= 0m)
            {
                continue;
            }

            decimal allocated = Math.Min(available, remaining);
            target.Reserved += allocated;
            target.UpdatedAt = now;

            backorder.AllocatedQty += allocated;
            backorder.UpdatedAt = now;
            if (backorder.AllocatedQty >= backorder.Qty)
            {
                backorder.Status = BackorderStatus.Fulfilled;
            }

            db.Reservations.Add(new Reservation
            {
                Id = Guid.NewGuid(),
                SalesOrderId = backorder.SalesOrderId,
                SalesOrderLineId = backorder.SalesOrderLineId,
                ProductId = backorder.ProductId,
                WarehouseId = backorder.WarehouseId,
                LocationId = target.LocationId,
                SellingBranchId = backorder.SellingBranchId,
                Qty = allocated,
                Status = ReservationStatus.Unpicked,
                Priority = backorder.Priority,
                CreatedAt = now,
            });
        }
    }
}