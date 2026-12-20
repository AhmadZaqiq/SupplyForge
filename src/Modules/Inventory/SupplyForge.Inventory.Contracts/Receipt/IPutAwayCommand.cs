namespace SupplyForge.Inventory.Contracts.Receipt;

/// <summary>
/// Command contract for Inbound to post a putaway through Inventory (INB-060,
/// MOD-TXN-01, MOD-4). Inventory owns stock movements; Inbound orchestrates
/// the putaway and calls this interface in-process within the same ambient
/// transaction. A putaway moves stock from a source location (Receiving or
/// Quarantine) to a Storage location within the same warehouse.
/// </summary>
public interface IPutAwayCommand
{
    /// <summary>
    /// Posts a putaway: a TransferOut stock movement from <paramref name="fromLocationId"/>
    /// and a TransferIn stock movement to <paramref name="toLocationId"/>, updates
    /// StockBalance for both locations, all within the caller's ambient transaction.
    /// Idempotent by <paramref name="idempotencyKey"/> (IDEM-01…05).
    /// </summary>
    /// <param name="receiptLineId">The goods receipt line being put away.</param>
    /// <param name="productId">The product being put away.</param>
    /// <param name="warehouseId">The warehouse owning the stock.</param>
    /// <param name="fromLocationId">The source location (Receiving or Quarantine).</param>
    /// <param name="toLocationId">The destination Storage location.</param>
    /// <param name="branchId">The branch owning the receipt.</param>
    /// <param name="putawayQty">Quantity to put away, scale 4, strictly positive.</param>
    /// <param name="unitCost">Unit cost at receipt, used for WAC, scale 8.</param>
    /// <param name="idempotencyKey">Idempotency key for this putaway operation.</param>
    /// <param name="correlationId">Correlation id for tracing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task PostPutawayAsync(
        Guid receiptLineId,
        Guid productId,
        Guid warehouseId,
        Guid fromLocationId,
        Guid toLocationId,
        Guid branchId,
        decimal putawayQty,
        decimal unitCost,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
