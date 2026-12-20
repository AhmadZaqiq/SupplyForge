using Microsoft.EntityFrameworkCore;
using SupplyForge.Shipping.Contracts;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure.Data;

namespace SupplyForge.Shipping.Infrastructure;

/// <summary>
/// Read-only carrier query (SHP-001, MOD-2). Carriers are company-wide, so no
/// branch scope applies. Inactive carriers are still returned; callers decide
/// whether an inactive carrier is acceptable for their use.
/// </summary>
public sealed class CarrierQueryService : ICarrierQuery
{
    private readonly ShippingDbContext _db;

    public CarrierQueryService(ShippingDbContext db)
    {
        _db = db;
    }

    public async Task<CarrierDto?> GetCarrierAsync(
        Guid carrierId,
        CancellationToken cancellationToken = default)
    {
        Carrier? carrier = await _db.Carriers
            .FirstOrDefaultAsync(c => c.Id == carrierId, cancellationToken);
        return carrier is null ? null : Map(carrier);
    }

    public async Task<CarrierDto?> GetActiveCarrierByCodeAsync(
        string code,
        CancellationToken cancellationToken = default)
    {
        Carrier? carrier = await _db.Carriers
            .FirstOrDefaultAsync(c => c.Code == code && c.IsActive, cancellationToken);
        return carrier is null ? null : Map(carrier);
    }

    private static CarrierDto Map(Carrier carrier) =>
        new(
            carrier.Id,
            carrier.Name,
            carrier.Code,
            carrier.ServiceLevels,
            carrier.ContactName,
            carrier.ContactPhone,
            carrier.ContactEmail,
            carrier.TrackingUrlPattern,
            carrier.IsActive,
            carrier.IntegrationType.ToString());
}