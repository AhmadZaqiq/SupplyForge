namespace SupplyForge.Sales;

/// <summary>
/// A single line of a <see cref="SalesOrder"/> (SAL-030, SAL-020, SAL-023).
/// The unit price is a snapshot of the product's configured default price
/// (SAL-020); the discount is line-level only (SAL-022) and is zero in P1 drafts
/// (any non-zero discount needs OD-04 approval before Confirm). Tax is computed
/// tax-exclusive on the net (FIN-CALC-05/06) and stored separately.
/// <para>
/// ProductId is identifier-validated only, not existence-checked in the domain
/// (DM-4); the service resolves the default price via <c>IProductQuery</c>.
/// </para>
/// </summary>
public class SalesOrderLine
{
    public Guid Id { get; set; }

    public Guid SalesOrderId { get; set; }

    /// <summary>Product ordered (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>
    /// Warehouse chosen for this line at confirmation (SAL-044 selection;
    /// identifier only, no cross-schema FK, DM-4). Null while the order is a
    /// Draft; set once when the order confirms, inside the selling branch.
    /// </summary>
    public Guid? WarehouseId { get; set; }

    /// <summary>Quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal Qty { get; set; }

    public string Unit { get; set; } = string.Empty;

    /// <summary>Unit price snapshot from the product default price (SAL-020, SAL-024).</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>Line-level discount (SAL-022); zero in P1 drafts.</summary>
    public decimal Discount { get; set; }

    /// <summary>Tax rate percentage (FIN-CALC-10, ~6 dp) applied to the net.</summary>
    public decimal TaxRate { get; set; }

    /// <summary>Net = gross − discount, rounded at line time (FIN-CALC-06/09).</summary>
    public decimal NetAmount { get; set; }

    /// <summary>Tax on the net, rounded at line time (FIN-CALC-06/09).</summary>
    public decimal TaxAmount { get; set; }

    /// <summary>Line total = net + tax for display (FIN-CALC-06).</summary>
    public decimal TotalAmount { get; set; }
}