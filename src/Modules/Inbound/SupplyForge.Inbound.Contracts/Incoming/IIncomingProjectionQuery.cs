namespace SupplyForge.Inbound.Contracts.Incoming;

/// <summary>
/// Query contract for incoming stock projections from expected deliveries (INB-001).
/// Inventory uses this to project expected-delivery quantities into its
/// "incoming" stock bucket. Cross-module reads use public query contracts
/// (MOD-1); Inventory never reads Inbound tables directly.
/// </summary>
public interface IIncomingProjectionQuery
{
    /// <summary>
    /// Returns the total expected (not yet received) quantity per product
    /// Branch scope is enforced: the caller must have access to the
    /// warehouse's branch (BRN-012).
    /// </summary>
    /// <param name="productId">The product to query.</param>
    /// <param name="warehouseId">The warehouse to query.</param>
    /// <param name="cancellationToken">Cancellation token.</param>
    /// <returns>Total incoming (expected minus received) quantity.</returns>
    Task<decimal> GetIncomingQtyAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default);
}
