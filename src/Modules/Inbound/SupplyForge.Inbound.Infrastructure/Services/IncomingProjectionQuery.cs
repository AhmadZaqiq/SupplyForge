using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Contracts.Incoming;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;

namespace SupplyForge.Inbound.Infrastructure.Services;

/// <summary>
/// Production implementation of <see cref="IIncomingProjectionQuery"/> (INB-001).
/// Sums the not-yet-received expected quantity per product for a warehouse,
/// joining expected-delivery lines to their parent so the EF global query
/// filter on ExpectedDelivery.BranchId enforces branch scope (BRN-010/BRN-012).
/// Cancelled and Closed expected deliveries are excluded.
/// </summary>
public sealed class IncomingProjectionQuery : IIncomingProjectionQuery
{
    private readonly InboundDbContext _db;

    public IncomingProjectionQuery(InboundDbContext db)
    {
        _db = db;
    }

    public async Task<decimal> GetIncomingQtyAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        return await _db.ExpectedDeliveryLines
            .Join(
                _db.ExpectedDeliveries,
                line => line.ExpectedDeliveryId,
                delivery => delivery.Id,
                (line, delivery) => new { line, delivery })
            .Where(x => x.line.ProductId == productId
                && x.delivery.WarehouseId == warehouseId
                && x.delivery.Status == ExpectedDeliveryStatus.Open)
            .SumAsync(x => x.line.ExpectedQty - x.line.ReceivedQty, cancellationToken);
    }
}