namespace SupplyForge.MasterData.Contracts.Product;

/// <summary>
/// Query contract for reading product master data (INB-030).
/// Master Data owns product data; Inbound reads <c>RequiresInspection</c> via
/// this contract to avoid a compile-time dependency on Master Data implementation (MOD-2).
/// </summary>
public interface IProductQuery
{
    /// <summary>
    /// Returns the product's inspection requirement flag, or null if the product does not exist.
    /// </summary>
    Task<ProductDto?> GetProductAsync(
        Guid productId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only product data for inspection determination (INB-030).
/// </summary>
public sealed record ProductDto(
    Guid Id,
    bool RequiresInspection);
