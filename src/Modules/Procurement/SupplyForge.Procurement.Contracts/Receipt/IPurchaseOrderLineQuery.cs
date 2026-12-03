namespace SupplyForge.Procurement.Contracts.Receipt;

/// <summary>
/// Query contract for validating that a purchase order line exists (INB-011)
/// and for reading PO line ordered qty + tolerance (PRC-056, INB-023).
/// Procurement owns PO lines; Inbound queries this contract to confirm a GR
// line references a matching PO line before allowing receipt into stock.
// Cross-module read via public query contract (MOD-1).
/// </summary>
public interface IPurchaseOrderLineQuery
{
    /// <summary>
    /// Returns true when a purchase order line exists for the given
    /// <paramref name="purchaseOrderId"/> and <paramref name="productId"/> combination.
    /// </summary>
    Task<bool> PoLineExistsAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the PO line's ordered quantity, tolerance percent, and already
    /// received quantity for over-receipt tolerance validation (PRC-056, INB-023).
    /// Returns null when no matching PO line exists.
    /// </summary>
    Task<PoLineDto?> GetPoLineAsync(
        Guid purchaseOrderId,
        Guid productId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Purchase order line data for tolerance validation (PRC-056, INB-023)
/// and three-way matching (FIN-003).
/// </summary>
public sealed record PoLineDto(
    decimal OrderedQty,
    decimal TolerancePercent,
    decimal ReceivedQty,
    decimal Price);
