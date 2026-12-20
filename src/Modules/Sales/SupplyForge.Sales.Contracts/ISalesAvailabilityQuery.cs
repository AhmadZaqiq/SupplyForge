namespace SupplyForge.Sales.Contracts;

/// <summary>
/// Sales-owned availability query (SAL-033, SAL-040). Exposes the Inventory
/// availability buckets for order-entry guidance through a Sales contract, so the
/// API layer depends only on Sales. The implementation delegates to Inventory's
/// public <c>IAvailabilityQueryService</c> (MOD-2) and never fabricates a
/// reserved quantity — a Draft is never confirmed on availability alone.
/// </summary>
public interface ISalesAvailabilityQuery
{
    /// <summary>
    /// Returns the availability buckets for a product at a warehouse, or null if
    /// the warehouse does not exist / is outside the caller's branch scope.
    /// </summary>
    Task<SalesAvailabilityDto?> GetAvailabilityAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only availability buckets for order entry (SAL-040). All quantities are
/// in base units (DM-2 scale 4).
/// </summary>
public sealed record SalesAvailabilityDto(
    Guid ProductId,
    Guid WarehouseId,
    decimal OnHand,
    decimal Available,
    decimal Reserved,
    decimal Blocked,
    decimal InTransit,
    decimal IncomingQty,
    DateTimeOffset? IncomingDate);