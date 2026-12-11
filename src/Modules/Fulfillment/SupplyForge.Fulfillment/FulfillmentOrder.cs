namespace SupplyForge.Fulfillment;

/// <summary>
/// One warehouse's fulfillment demand for a confirmed Sales Order (FUL-001,
/// FUL-002). Branch-owned via the selling <see cref="BranchId"/> (BRN-010);
/// exactly one row per (SalesOrderId, WarehouseId). Lines snapshot the
/// reserved quantities at creation (FUL-010 pick list).
/// </summary>
public class FulfillmentOrder
{
    public Guid Id { get; set; }

    public Guid SalesOrderId { get; set; }

    /// <summary>Selling branch that owns the demand (BRN-010).</summary>
    public Guid BranchId { get; set; }

    public Guid WarehouseId { get; set; }

    public string Status { get; set; } = FulfillmentOrderStatus.Pending;

    /// <summary>Requested delivery snapshot from the Sales Order (FUL-003 priority/due).</summary>
    public DateTimeOffset? RequestedDelivery { get; set; }

    /// <summary>Operator who claimed the pick list (FUL-011); null until claimed.</summary>
    public Guid? AssignedUserId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public List<FulfillmentLine> Lines { get; set; } = [];
}
