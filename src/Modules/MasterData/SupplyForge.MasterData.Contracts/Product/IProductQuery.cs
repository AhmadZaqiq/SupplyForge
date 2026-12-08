namespace SupplyForge.MasterData.Contracts.Product;

/// <summary>
/// Query contract for reading product master data (INB-030, SAL-020).
/// Master Data owns product data; other modules read it through this contract
/// to avoid a compile-time dependency on Master Data implementation (MOD-2).
/// </summary>
public interface IProductQuery
{
    /// <summary>
    /// Returns the product's inspection requirement, default sell price and
    /// identity, or null if the product does not exist.
    /// </summary>
    Task<ProductDto?> GetProductAsync(
        Guid productId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only product data (INB-030 inspection; SAL-020 default price).
/// </summary>
public sealed record ProductDto(
    Guid Id,
    bool RequiresInspection,
    decimal DefaultPrice = 0m,
    string Code = "",
    string Name = "");