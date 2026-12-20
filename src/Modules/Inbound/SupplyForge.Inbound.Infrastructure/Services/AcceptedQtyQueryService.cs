using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Contracts.Receipt;
using SupplyForge.Inbound.Infrastructure.Data;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Query contract implementation for accepted received quantity per PO line
/// (FIN-003 three-way match). Queries GoodsReceiptLine.AcceptedQty through
/// GoodsReceipt so the EF global query filter on GoodsReceipt.BranchId
/// enforces branch scope (BRN-010).
/// </summary>
public sealed class AcceptedQtyQueryService : IAcceptedQtyQuery
{
    private readonly InboundDbContext _db;

    public AcceptedQtyQueryService(InboundDbContext db)
    {
        _db = db;
    }

    public async Task<decimal> GetAcceptedQtyAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        return await _db.GoodsReceiptLines
            .Include(l => l.GoodsReceipt)
            .Where(l => l.PurchaseOrderId == purchaseOrderId && l.ProductId == productId)
            .SumAsync(l => l.AcceptedQty, cancellationToken);
    }
}
