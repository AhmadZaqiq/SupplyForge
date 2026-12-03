using Microsoft.EntityFrameworkCore;
using SupplyForge.Procurement.Contracts.Receipt;
using SupplyForge.Procurement.Infrastructure.Data;

namespace SupplyForge.Procurement.Infrastructure;

/// <summary>
/// Query contract implementation for purchase order line validation (INB-011)
/// and tolerance/matching data (PRC-056, INB-023, FIN-003).
/// Queries through PurchaseOrder so the EF global query filter on
/// PurchaseOrder.BranchId enforces branch scope (BRN-010).
/// </summary>
public sealed class PurchaseOrderLineQueryService : IPurchaseOrderLineQuery
{
    private readonly ProcurementDbContext _db;

    public PurchaseOrderLineQueryService(ProcurementDbContext db)
    {
        _db = db;
    }

    public async Task<bool> PoLineExistsAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        var po = await _db.PurchaseOrders
            .Include(po => po.Lines)
            .FirstOrDefaultAsync(po => po.Id == purchaseOrderId, cancellationToken);

        return po?.Lines.Any(l => l.ProductId == productId) ?? false;
    }

    public async Task<PoLineDto?> GetPoLineAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        var po = await _db.PurchaseOrders
            .Include(po => po.Lines)
            .FirstOrDefaultAsync(po => po.Id == purchaseOrderId, cancellationToken);

        var line = po?.Lines.FirstOrDefault(l => l.ProductId == productId);
        if (line == null)
        {
            return null;
        }

        return new PoLineDto(line.OrderedQty, line.TolerancePercent, line.ReceivedQty, line.Price);
    }
}
