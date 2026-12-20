namespace SupplyForge.Inventory.Contracts.Reservation;

/// <summary>
/// One active reservation row read for Fulfillment pick-task creation
/// (FUL-001/FUL-010). <see cref="Qty"/> is the total outstanding reserved
/// quantity (unpicked + picked); <see cref="PickedQty"/> is the
/// picked-reserved portion already in Staging (INV-024).
/// </summary>
public sealed record ReservationInfoDto(
    Guid SalesOrderId,
    Guid SalesOrderLineId,
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    Guid SellingBranchId,
    decimal Qty,
    decimal PickedQty,
    string Status,
    DateTimeOffset Priority);

/// <summary>
/// Read contract for active reservations (MOD-2). Inventory owns the
/// Reservation ledger; other modules (Fulfillment) read it here instead of
/// touching Inventory tables. Branch enforcement stays with the caller:
/// Fulfillment verifies the Sales Order branch it already authorized.
/// </summary>
public interface IReservationQuery
{
    /// <summary>Active reservations for a Sales Order, FIFO order (Priority, SalesOrderLineId).</summary>
    Task<IReadOnlyList<ReservationInfoDto>> GetActiveReservationsAsync(
        Guid salesOrderId,
        CancellationToken cancellationToken = default);
}
