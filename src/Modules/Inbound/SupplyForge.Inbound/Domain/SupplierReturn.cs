namespace SupplyForge.Inbound.Domain;

/// <summary>
/// Supplier return document (INB-039, INB-040). A separate document from
/// inspection rejection (INB-037): it references rejected/shortage-surplus
/// quantity and is never auto-created from inspection. Statuses per INB-040:
/// Draft, Approved, Shipped, Confirmed by Supplier, Closed, Cancelled.
/// <para>
/// Cross-module references (SupplierId, WarehouseId, BranchId, line ProductId,
/// source GoodsReceiptLineId) are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class SupplierReturn
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on ship (INB-040). Null while Draft/Approved.</summary>
    public string? ReturnNumber { get; set; }

    /// <summary>Branch that owns this supplier return (derived from the source receipt/warehouse).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (INB-040, DM-5).</summary>
    public string Status { get; set; } = SupplierReturnStatus.Draft;

    /// <summary>Supplier the return is sent to (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Destination warehouse the return stock leaves from (no cross-schema FK, DM-4).</summary>
    public Guid WarehouseId { get; set; }

    /// <summary>Reason for the return (INB-040).</summary>
    public string Reason { get; set; } = string.Empty;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    /// <summary>When the return was shipped to the supplier (INB-041).</summary>
    public DateTimeOffset? ShippedAt { get; set; }

    /// <summary>When the supplier confirmed receipt of the return (INB-040).</summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<SupplierReturnLine> Lines { get; set; } = new List<SupplierReturnLine>();
}

/// <summary>
/// A single line of a <see cref="SupplierReturn"/> (INB-040): the product,
/// returned quantity, and the source goods receipt line it references.
/// Quantity is strictly positive (DM-2 scale 4).
/// </summary>
public class SupplierReturnLine
{
    public Guid Id { get; set; }

    public Guid SupplierReturnId { get; set; }

    /// <summary>The supplier return this line belongs to (navigation).</summary>
    public SupplierReturn SupplierReturn { get; set; } = null!;

    /// <summary>Source goods receipt line the returned quantity came from (INB-037/040).</summary>
    public Guid GoodsReceiptLineId { get; set; }

    /// <summary>Product being returned (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Returned quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal Quantity { get; set; }

    /// <summary>Storage/quarantine location the returned stock leaves from (INB-041).</summary>
    public Guid LocationId { get; set; }

    /// <summary>Unit cost at return, used for the return movement valuation (scale 8).</summary>
    public decimal UnitCost { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Supplier return status string codes (INB-040, DM-5).
/// </summary>
public static class SupplierReturnStatus
{
    public const string Draft = "Draft";
    public const string Approved = "Approved";
    public const string Shipped = "Shipped";
    public const string ConfirmedBySupplier = "Confirmed by Supplier";
    public const string Closed = "Closed";
    public const string Cancelled = "Cancelled";

    public static bool IsValid(string status) =>
        status == Draft
        || status == Approved
        || status == Shipped
        || status == ConfirmedBySupplier
        || status == Closed
        || status == Cancelled;
}