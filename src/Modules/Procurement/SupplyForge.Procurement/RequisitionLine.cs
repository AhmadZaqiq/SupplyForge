namespace SupplyForge.Procurement;

/// <summary>
/// A single line of a <see cref="PurchaseRequisition"/> (PRC-001): the product,
/// quantity, unit and (optional) needed-by date. Quantity is strictly positive
/// (DM-2 scale 4). ProductId is identifier-validated only, not existence-checked
/// (DM-4, no cross-schema FK).
/// </summary>
public class RequisitionLine
{
    public Guid Id { get; set; }

    public Guid PurchaseRequisitionId { get; set; }

    /// <summary>Product the branch needs (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal Qty { get; set; }

    public string Unit { get; set; } = string.Empty;

    public DateTimeOffset? NeededBy { get; set; }
}