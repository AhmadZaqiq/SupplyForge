namespace SupplyForge.Inventory.Domain;

/// <summary>
/// A stock reservation (INV-020…026, D-14). The authoritative ledger: per Sales
/// Order line, the quantity reserved at a specific warehouse/location, the selling
/// branch, and the FIFO <see cref="Priority"/> (= <c>SalesOrder.ConfirmedAt</c>,
/// set once at confirmation and immutable thereafter).
/// <para>
/// <see cref="Qty"/> is the outstanding reserved quantity (unpicked + picked, not
/// yet consumed/released). <c>StockBalance.Reserved</c> is a denormalized cache
/// equal to the sum of <see cref="Qty"/> over active statuses, maintained in the
/// same transaction. <see cref="Status"/> tracks the lifecycle (INV-024).
/// </para>
/// </summary>
public class Reservation
{
    public Guid Id { get; set; }

    public Guid SalesOrderId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    public Guid WarehouseId { get; set; }

    public Guid LocationId { get; set; }

    /// <summary>Selling branch that owns the demand (BRN-010, D-14 same-branch default).</summary>
    public Guid SellingBranchId { get; set; }

    /// <summary>Outstanding reserved quantity (base units, scale 4).</summary>
    public decimal Qty { get; set; }

    public ReservationStatus Status { get; set; } = ReservationStatus.Unpicked;

    /// <summary>FIFO priority = <c>SalesOrder.ConfirmedAt</c> (immutable; set once).</summary>
    public DateTimeOffset Priority { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    /// <summary>Optional expiry (INV-027, P2). Null in P1.</summary>
    public DateTimeOffset? ExpiresAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    /// <summary>Statuses whose <see cref="Qty"/> contributes to the reserved cache.</summary>
    public static bool IsActive(ReservationStatus status) =>
        status is ReservationStatus.Unpicked
            or ReservationStatus.PartiallyPicked
            or ReservationStatus.Picked
            or ReservationStatus.PartiallyConsumed;
}