using SupplyForge.Inventory.Contracts.Availability;
using SupplyForge.Sales.Contracts;

namespace SupplyForge.Sales.Infrastructure;

/// <summary>
/// Production implementation of <see cref="ISalesAvailabilityQuery"/> (SAL-033,
/// SAL-040). Delegates to Inventory's public <c>IAvailabilityQueryService</c>
/// (MOD-2) and re-exposes the buckets through a Sales contract. It never
/// fabricates a reserved quantity: a null result (warehouse missing / out of
/// scope) is surfaced as null, and a Draft is never confirmed on availability
/// alone (reservation requires D-14).
/// </summary>
public sealed class SalesAvailabilityQuery : ISalesAvailabilityQuery
{
    private readonly IAvailabilityQueryService _availability;

    public SalesAvailabilityQuery(IAvailabilityQueryService availability)
    {
        _availability = availability;
    }

    public async Task<SalesAvailabilityDto?> GetAvailabilityAsync(
        Guid productId,
        Guid warehouseId,
        CancellationToken cancellationToken = default)
    {
        try
        {
            AvailabilityResultDto dto = await _availability.GetAvailabilityAsync(
                productId, warehouseId, cancellationToken);
            return new SalesAvailabilityDto(
                dto.ProductId, dto.WarehouseId, dto.OnHand, dto.Available, dto.Reserved,
                dto.Blocked, dto.InTransit, dto.IncomingQty, dto.IncomingDate);
        }
        catch (InvalidOperationException)
        {
            // Warehouse not found / out of scope (BRN-012) — surface as no data.
            return null;
        }
    }
}