namespace SupplyForge.Procurement.Contracts.Receipt;

/// <summary>
/// Command contract for Inbound to update PO received quantities through Procurement (PRC-055,
/// MOD-4). Procurement owns PO received counters; Inbound orchestrates the receipt
/// and calls this interface in-process within the same ambient transaction.
/// </summary>
public interface IPurchaseOrderReceiptUpdate
{
    /// <summary>
    /// Updates the received quantity on a PO line and transitions the PO status
    /// to PartiallyReceived/Received as applicable (PRC-051). Idempotent by
    /// <paramref name="idempotencyKey"/> (IDEM-01…05).
    /// </summary>
    /// <param name="purchaseOrderId">The purchase order to update.</param>
    /// <param name="productId">The product received on the PO line.</param>
    /// <param name="receivedQtyDelta">Additional received quantity, scale 4.</param>
    /// <param name="rejectedQtyDelta">Additional rejected quantity, scale 4.</param>
    /// <param name="idempotencyKey">Idempotency key for this update.</param>
    /// <param name="correlationId">Correlation id for tracing.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    Task UpdateReceivedQtyAsync(
        Guid purchaseOrderId,
        Guid productId,
        decimal receivedQtyDelta,
        decimal rejectedQtyDelta,
        string idempotencyKey,
        string? correlationId = null,
        CancellationToken cancellationToken = default);
}
