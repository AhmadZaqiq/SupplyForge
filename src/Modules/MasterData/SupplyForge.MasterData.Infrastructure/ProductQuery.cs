using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Infrastructure.Data;

namespace SupplyForge.MasterData.Infrastructure;

/// <summary>
/// Production implementation of <see cref="IProductQuery"/> (INB-030, SAL-020).
/// Reads the product inspection requirement and default sell price from the
/// master_data schema so other modules need not reference Master Data
/// implementation (MOD-2). Product is company-shared (no branch filter), so no
/// branch scope applies.
/// </summary>
public sealed class ProductQuery : IProductQuery
{
    private readonly MasterDataDbContext _db;

    public ProductQuery(MasterDataDbContext db)
    {
        _db = db;
    }

    public async Task<ProductDto?> GetProductAsync(
        Guid productId,
        CancellationToken cancellationToken = default)
    {
        return await _db.Products
            .Where(p => p.Id == productId)
            .Select(p => new ProductDto(p.Id, p.RequiresInspection, p.DefaultPrice, p.Code, p.Name))
            .FirstOrDefaultAsync(cancellationToken);
    }
}