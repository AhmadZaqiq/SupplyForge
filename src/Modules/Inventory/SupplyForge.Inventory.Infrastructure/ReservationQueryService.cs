using Microsoft.EntityFrameworkCore;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;

namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Reservation read side (FUL-001/FUL-010): active reservations for a Sales
/// Order in FIFO order. Read-only; branch authorization is the caller's job
/// (the Sales Order branch is checked by Fulfillment before calling).
/// </summary>
public sealed class ReservationQueryService : IReservationQuery
{
    private static readonly ReservationStatus[] ActiveStatuses =
    {
        ReservationStatus.Unpicked,
        ReservationStatus.PartiallyPicked,
        ReservationStatus.Picked,
        ReservationStatus.PartiallyConsumed,
    };

    private readonly InventoryDbContext _db;

    public ReservationQueryService(InventoryDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<ReservationInfoDto>> GetActiveReservationsAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Reservations
            .AsNoTracking()
            .Where(r => r.SalesOrderId == salesOrderId && ActiveStatuses.Contains(r.Status))
            .OrderBy(r => r.Priority)
            .ThenBy(r => r.SalesOrderLineId)
            .Select(r => new ReservationInfoDto(
                r.SalesOrderId,
                r.SalesOrderLineId,
                r.ProductId,
                r.WarehouseId,
                r.LocationId,
                r.SellingBranchId,
                r.Qty,
                0m, // PickedQty column arrives with the INV-024 increment; mapped there.
                r.Status.ToString(),
                r.Priority))
            .ToListAsync(cancellationToken);
    }
}
