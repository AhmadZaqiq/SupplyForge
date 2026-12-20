namespace SupplyForge.Inbound.Domain;

/// <summary>
/// Expected delivery created from an approved Purchase Order (INB-001).
/// Created on PO Approved, not only when Sent (consistent with TD-9).
/// Tracks expected quantities and dates per product and warehouse.
/// <para>
/// Cross-module references (PurchaseOrderId, SupplierId, WarehouseId,
/// BranchId, ProductId) are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class ExpectedDelivery
{
    public Guid Id { get; set; }

    /// <summary>Source purchase order (no cross-schema FK, DM-4).</summary>
    public Guid PurchaseOrderId { get; set; }

    /// <summary>Branch that owns this expected delivery (derived from warehouse).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (DM-5).</summary>
    public string Status { get; set; } = ExpectedDeliveryStatus.Open;

    /// <summary>Expected delivery date (INB-001).</summary>
    public DateTimeOffset ExpectedDate { get; set; }

    /// <summary>
    /// True when <see cref="ExpectedDate"/> is in the past and the delivery
    /// is still Open (INB-002). Not persisted; computed in the domain layer.
    /// </summary>
    public bool IsPastExpected =>
        ExpectedDate < DateTimeOffset.UtcNow &&
        Status == ExpectedDeliveryStatus.Open;

    /// <summary>Destination warehouse (no cross-schema FK, DM-4).</summary>
    public Guid WarehouseId { get; set; }

    /// <summary>Supplier (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid SupplierId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<ExpectedDeliveryLine> Lines { get; set; } = new List<ExpectedDeliveryLine>();
}

/// <summary>
/// A single line of an <see cref="ExpectedDelivery"/> (INB-001): expected
/// quantity per product.
/// </summary>
public class ExpectedDeliveryLine
{
    public Guid Id { get; set; }

    public Guid ExpectedDeliveryId { get; set; }

    /// <summary>Product expected (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Expected quantity, scale 4 (DM-2).</summary>
    public decimal ExpectedQty { get; set; }

    /// <summary>Received quantity, scale 4 (DM-2). Updated by Goods Receipt.</summary>
    public decimal ReceivedQty { get; set; }

    public string Unit { get; set; } = string.Empty;
}

/// <summary>
/// Expected delivery status string codes (DM-5).
/// </summary>
public static class ExpectedDeliveryStatus
{
    public const string Open = "Open";
    public const string Cancelled = "Cancelled";
    public const string Closed = "Closed";
}
