namespace SupplyForge.Inventory.Contracts.Receipt;

/// <summary>
/// Command contract for Inbound to post a supplier-return stock movement
/// through Inventory (INB-041, MOD-TXN-01, MOD-4). Inventory owns stock
/// movements; Inbound orchestrates the return and calls this interface
/// in-process within the same ambient transaction. A supplier return moves
/// stock out of Quarantine (or an agreed location) to the supplier.
/// </summary>
public interface ISupplierReturnCommand
{
    /// <summary>
    /// Posts a SupplierReturn outbound stock movement from
    /// <paramref name="fromLocationId"/>, updates StockBalance, all within the
    /// caller's ambient transaction. Idempotent by
    /// <paramref name="idempotencyKey"/> (IDEM-01…05).
    /// </summary>
    /// <param name="supplierReturnId">The supplier return id (source document).</param>
    /// <param name="supplierReturnLineId">The supplier return line id.</param>
    /// <param name="productId">The product being returned.</param>
    /// <param name="warehouseId">The source warehouse.</param>
    /// <param name="fromLocationId">The source location (Quarantine or agreed).</param>
    /// <param name="branchId">The branch owning the return.</param>
    /// <param name="returnQty">Quantity to return, scale 4, strictly positive.</param>
    /// <param name="unitCost">Unit cost at return, scale 8.</param>
    /// <param name="idempotencyKey">Idempotency key for this return line.</param>
    /// <param name="correlationId">Correlation id for tracing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PostReturnAsync(
        Guid supplierReturnId,
        Guid supplierReturnLineId,
        Guid productId,
        Guid warehouseId,
        Guid fromLocationId,
        Guid branchId,
        decimal returnQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}