using Microsoft.EntityFrameworkCore;
using SupplyForge.Inventory.Contracts.History;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;

namespace SupplyForge.Inventory.Infrastructure;

public sealed class StockMovementHistoryService : IStockMovementHistoryService
{
    private const int DefaultTake = 100;
    private const int MaxTake = 1000;

    private readonly InventoryDbContext _db;
    private readonly ICurrentBranchScope _branchScope;
    private readonly IBranchGuard _branchGuard;

    public StockMovementHistoryService(
        InventoryDbContext db,
        ICurrentBranchScope branchScope,
        IBranchGuard branchGuard)
    {
        _db = db;
        _branchScope = branchScope;
        _branchGuard = branchGuard;
    }

    public async Task<StockMovementHistoryResult> QueryAsync(
        StockMovementHistoryQuery query,
        CancellationToken cancellationToken = default)
    {
        if (query is null) throw new ArgumentNullException(nameof(query));
        if (query.Skip < 0) throw new ArgumentOutOfRangeException(nameof(query.Skip), "Skip must be non-negative.");

        int take = query.Take <= 0 ? DefaultTake : Math.Min(query.Take, MaxTake);

        var q = _db.StockMovements.AsNoTracking();

        if (query.ProductId.HasValue) q = q.Where(m => m.ProductId == query.ProductId.Value);
        if (query.WarehouseId.HasValue) q = q.Where(m => m.WarehouseId == query.WarehouseId.Value);
        if (query.LocationId.HasValue) q = q.Where(m => m.LocationId == query.LocationId.Value);

        // Branch authorization: never trust caller-supplied BranchId without validation.
        if (query.BranchId.HasValue)
        {
            _branchGuard.RequireAccess(query.BranchId.Value);
            q = q.Where(m => m.BranchId == query.BranchId.Value);
        }
        else if (!_branchScope.CanAccess(Guid.Empty))
        {
            // Non-system, non-company-wide caller: restrict to all accessible branches.
            var accessible = _branchScope.GetAccessibleBranchIds();
            q = q.Where(m => accessible.Contains(m.BranchId));
        }

        if (!string.IsNullOrWhiteSpace(query.SourceDocumentType))
            q = q.Where(m => m.SourceDocumentType == query.SourceDocumentType);
        if (query.SourceDocumentId.HasValue)
            q = q.Where(m => m.SourceDocumentId == query.SourceDocumentId.Value);

        if (query.From.HasValue) q = q.Where(m => m.CreatedAt >= query.From.Value);
        if (query.To.HasValue) q = q.Where(m => m.CreatedAt <= query.To.Value);

        // TotalCount calculated after all filters (including branch authorization) but before pagination.
        int totalCount = await q.CountAsync(cancellationToken);

        var items = await q
            .OrderByDescending(m => m.CreatedAt)
            .ThenByDescending(m => m.MovementId)
            .Skip(query.Skip)
            .Take(take)
            .Select(m => new StockMovementHistoryEntry(
                m.MovementId, m.MovementType, m.ProductId, m.WarehouseId, m.LocationId,
                m.BranchId, m.Qty, m.UnitCost, m.SourceDocumentType,
                m.SourceDocumentId, m.CreatedAt))
            .ToListAsync(cancellationToken);

        // Note: CountAsync and the page query are separate round trips and may observe
        // concurrent changes under READ COMMITTED (no snapshot isolation configured).
        return new StockMovementHistoryResult(items, totalCount);
    }
}
