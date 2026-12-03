namespace SupplyForge.Inventory.Contracts.Receipt;

/// <summary>
/// Command contract for Inbound to post a goods receipt through Inventory (INB-025,
/// MOD-TXN-01, MOD-4). Inventory owns stock movements; Inbound orchestrates the
/// receipt and calls this interface in-process within the same ambient transaction.
/// </summary>
public interface IInventoryReceiptCommand
{
    /// <summary>
    /// Posts a Receipt stock movement, updates StockBalance and ProductCost (WAC),
    /// all within the caller's ambient transaction. Idempotent by
    /// <paramref name="idempotencyKey"/> (IDEM-01…05).
    /// </summary>
    /// <param name="receiptId">The goods receipt id (source document reference).</param>
    /// <param name="receiptLineId">The goods receipt line id.</param>
    /// <param name="productId">The product being received.</param>
    /// <param name="warehouseId">The destination warehouse.</param>
    /// <param name="locationId">The destination location (Quarantine if inspection required, Receiving otherwise).</param>
    /// <param name="branchId">The branch owning the receipt.</param>
    /// <param name="receivedQty">Quantity received, scale 4, strictly positive.</param>
    /// <param name="unitCost">Unit cost at receipt, used for WAC, scale 8.</param>
    /// <param name="idempotencyKey">Idempotency key for this receipt line.</param>
    /// <param name="correlationId">Correlation id for tracing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PostReceiptAsync(
        Guid receiptId,
        Guid receiptLineId,
        Guid productId,
        Guid warehouseId,
        Guid locationId,
        Guid branchId,
        decimal receivedQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
