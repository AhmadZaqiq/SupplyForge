using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.MasterData.Infrastructure.Data;

namespace SupplyForge.MasterData.Infrastructure.Warehouse;

/// <summary>
/// Implementation of <see cref="IWarehouseQuery"/> (SAL-044). The branch is an
/// explicit parameter (the caller has already been branch-checked), so the
/// read ignores the ambient query filter and matches on BranchId exactly;
/// ordering by (Code, Id) makes best-availability ties deterministic.
/// </summary>
public sealed class WarehouseQuery : IWarehouseQuery
{
    private readonly MasterDataDbContext _db;

    public WarehouseQuery(MasterDataDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<WarehouseDto>> GetWarehousesByBranchAsync(
        Guid branchId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Warehouses
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(w => w.BranchId == branchId)
            .OrderBy(w => w.Code)
            .ThenBy(w => w.Id)
            .Select(w => new WarehouseDto(w.Id, w.Code, w.Name, w.BranchId, w.IsActive))
            .ToListAsync(cancellationToken);
    }
}
