namespace SupplyForge.Inventory.Domain;

/// <summary>
/// A persistent pending-demand (backorder) row (INV-023, D-14 §3a). When a
/// reservation cannot be fully satisfied from available stock, the unfulfilled
/// remainder is recorded here so the <see cref="BackorderAllocator"/> can satisfy
/// the oldest eligible demand first (FIFO, INV-022) on any later increase in
/// available stock or release of reserved capacity.
/// <para>
/// This is Inventory's <b>stock-allocation</b> queue. The Sales-side backorder
/// (customer order management) is a separate downstream concern; Inventory reports
/// the backordered quantity to Sales via the reservation result and, once Sales
/// Confirm exists, an outbox event. <see cref="Qty"/> is the original backordered
/// quantity (immutable); <see cref="AllocatedQty"/> is how much has since been
/// allocated; the outstanding remainder is <c>Qty − AllocatedQty</c>.
/// </para>
/// </summary>
public class Backorder
{
    public Guid Id { get; set; }

    public Guid SalesOrderId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    /// <summary>Selling branch that owns the demand (BRN-010, D-14 same-branch default).</summary>
    public Guid SellingBranchId { get; set; }

    public Guid ProductId { get; set; }

    public Guid WarehouseId { get; set; }

    /// <summary>Requested location, or null = any eligible Storage location.</summary>
    public Guid? LocationId { get; set; }

    /// <summary>Original backordered quantity (base units, scale 4, immutable, &gt; 0).</summary>
    public decimal Qty { get; set; }

    /// <summary>Quantity already allocated to a <see cref="Reservation"/> (0 ≤ AllocatedQty ≤ Qty).</summary>
    public decimal AllocatedQty { get; set; }

    public BackorderStatus Status { get; set; } = BackorderStatus.Pending;

    /// <summary>FIFO priority = <c>SalesOrder.ConfirmedAt</c> (immutable; set once).</summary>
    public DateTimeOffset Priority { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    /// <summary>Outstanding unallocated remainder.</summary>
    public decimal Remaining => Qty - AllocatedQty;
}