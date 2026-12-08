namespace SupplyForge.Sales;

/// <summary>
/// Sales Order aggregate root (SAL-030). A branch-owned document (the selling
/// branch) that lists the products a customer orders, with a price snapshot,
/// discount and tax per line. A3 implements Draft creation only (SAL-031
/// statuses exist, but Confirm is blocked on stock reservation and credit).
/// <para>
/// Cross-module references (CustomerId, addresses, line ProductId) are plain
/// Guids with no cross-schema FK (DM-4). Sales never reads Finance tables
/// (SAL-074, MOD-9); credit context comes from <c>ICreditExposureQuery</c>.
/// </para>
/// </summary>
public class SalesOrder
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on Confirm (PLT-073a). Null while Draft.</summary>
    public string? OrderNumber { get; set; }

    /// <summary>Selling branch that owns this order (SAL-030, BRN-010).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Customer the order is for (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid CustomerId { get; set; }

    /// <summary>Optional default billing address (identifier only, DM-4).</summary>
    public Guid? BillingAddressId { get; set; }

    /// <summary>Optional default shipping address (identifier only, DM-4).</summary>
    public Guid? ShippingAddressId { get; set; }

    /// <summary>Payment / delivery terms text (SAL-030).</summary>
    public string? Terms { get; set; }

    /// <summary>Requested delivery date (SAL-030).</summary>
    public DateTimeOffset? RequestedDelivery { get; set; }

    public string? Notes { get; set; }

    /// <summary>Status string code (SAL-031, DM-5).</summary>
    public string Status { get; set; } = SalesOrderStatus.Draft;

    /// <summary>
    /// Confirmation timestamp (SAL-031, SAL-041 FIFO). Null while Draft; set once
    /// at confirmation and immutable thereafter (SAL-024 prices frozen; FIFO by
    /// confirmation time). Never re-set on a later transition.
    /// </summary>
    public DateTimeOffset? ConfirmedAt { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<SalesOrderLine> Lines { get; set; } = new List<SalesOrderLine>();
}