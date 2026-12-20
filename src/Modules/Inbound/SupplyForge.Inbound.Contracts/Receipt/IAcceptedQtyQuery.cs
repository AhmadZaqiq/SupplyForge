namespace SupplyForge.Inbound.Contracts.Receipt;

/// <summary>
/// Query contract for reading accepted (inspection-passed) received quantity
/// per purchase order line (FIN-003 three-way match).
/// Inbound owns GoodsReceiptLine.AcceptedQty; Finance queries this contract
/// to compare invoice qty against accepted qty.
/// Cross-module read via public query contract (MOD-1).
/// </summary>
public interface IAcceptedQtyQuery
{
    /// <summary>
    /// Returns the total accepted quantity across all goods receipt lines
    /// for the given purchase order and product.
    /// Returns 0 when no matching receipt lines exist.
    /// Branch scope is enforced: the caller must have access to the
    /// warehouse's branch (BRN-012).
    /// </summary>
    /// <param name="purchaseOrderId">The purchase order to query.</param>
    /// <param name="productId">The product to query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Total accepted quantity, scale 4.</returns>
    Task<decimal> GetAcceptedQtyAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default);
}
