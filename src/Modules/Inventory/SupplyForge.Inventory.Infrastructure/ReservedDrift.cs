namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// A reconciliation drift: the cached <c>StockBalance.Reserved</c> differs from
/// the authoritative Σ(active Reservation.Qty) for a balance (D-14 §4).
/// </summary>
public sealed record ReservedDrift(
    Guid ProductId,
    Guid WarehouseId,
    Guid LocationId,
    decimal CachedReserved,
    decimal ExpectedReserved);