using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Tax;
using SupplyForge.MasterData.Infrastructure.Data;

namespace SupplyForge.MasterData.Infrastructure;

/// <summary>
/// Production implementation of <see cref="ITaxRateQuery"/> (SAL-023).
/// Reads the active tax rate from the master_data schema so Sales need not
/// reference Master Data implementation (MOD-2). Tax rates are company-shared
/// configuration (no branch filter), so no branch scope applies.
/// </summary>
public sealed class TaxRateQuery : ITaxRateQuery
{
    private readonly MasterDataDbContext _db;

    public TaxRateQuery(MasterDataDbContext db)
    {
        _db = db;
    }

    public async Task<TaxRateDto?> GetTaxRateAsync(
        Guid taxRateId,
        CancellationToken cancellationToken = default)
    {
        return await _db.TaxRates
            .Where(t => t.Id == taxRateId && t.IsActive)
            .Select(t => new TaxRateDto(t.Id, t.Code, t.Rate))
            .FirstOrDefaultAsync(cancellationToken);
    }
}