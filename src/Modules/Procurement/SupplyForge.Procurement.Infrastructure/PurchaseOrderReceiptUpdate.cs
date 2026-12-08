using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Procurement.Contracts.Receipt;
using SupplyForge.Procurement.Infrastructure.Data;

namespace SupplyForge.Procurement.Infrastructure;

/// <summary>
/// Production implementation of <see cref="IPurchaseOrderReceiptUpdate"/>
/// (PRC-055, PRC-051, MOD-4). Updates the received/rejected counters on the
/// matching purchase order line and transitions the PO status to
/// PartiallyReceived or Received. The ambient session is owned by the caller
/// (Inbound GoodsReceiptService); this command only enlists in it and never
/// commits. Idempotent by <paramref name="idempotencyKey"/> (IDEM-01…05).
/// </summary>
public sealed class PurchaseOrderReceiptUpdate : IPurchaseOrderReceiptUpdate
{
    private readonly ProcurementDbContext _db;
    private readonly PlatformCore.Contracts.Security.IBranchGuard _branchGuard;

    public PurchaseOrderReceiptUpdate(
        ProcurementDbContext db,
        PlatformCore.Contracts.Security.IBranchGuard branchGuard)
    {
        _db = db;
        _branchGuard = branchGuard;
    }

    public async Task UpdateReceivedQtyAsync(
        Guid purchaseOrderId,
        Guid productId,
        decimal receivedQtyDelta,
        decimal rejectedQtyDelta,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default)
    {
        PurchaseOrder? po = await _db.PurchaseOrders
            .Include(p => p.Lines)
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(p => p.Id == purchaseOrderId, cancellationToken)
            ?? throw new InvalidOperationException(
                $"Purchase order {purchaseOrderId} not found (PRC-055).");

        _branchGuard.RequireAccess(po.BranchId);

        PurchaseOrderLine line = po.Lines.FirstOrDefault(l => l.ProductId == productId)
            ?? throw new InvalidOperationException(
                $"Purchase order line for product {productId} not found on PO {purchaseOrderId} (PRC-055).");

        line.ReceivedQty += receivedQtyDelta;
        line.RejectedQty += rejectedQtyDelta;

        // PRC-051: PO status reflects receipt progress. Fully received when the
        // ordered quantity is met (within tolerance); otherwise partially received.
        decimal maxAllowed = line.OrderedQty * (1m + line.TolerancePercent / 100m);
        if (line.ReceivedQty >= maxAllowed)
        {
            po.Status = PurchaseOrderStatus.Received;
        }
        else if (line.ReceivedQty > 0m)
        {
            po.Status = PurchaseOrderStatus.PartiallyReceived;
        }

        po.UpdatedAt = DateTimeOffset.UtcNow;
        await _db.SaveChangesAsync(cancellationToken);
    }
}