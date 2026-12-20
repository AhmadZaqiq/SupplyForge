namespace SupplyForge.MasterData.Contracts.Tax;

/// <summary>
/// Query contract for reading configured tax rates (SAL-023, FIN-CALC-10).
/// Master Data owns tax configuration; Sales reads the rate through this
/// contract to avoid a compile-time dependency on Master Data implementation
/// (MOD-2).
/// </summary>
public interface ITaxRateQuery
{
    /// <summary>
    /// Returns the active tax rate percentage (~6 dp), or null if the rate does
    /// not exist or is inactive.
    /// </summary>
    Task<TaxRateDto?> GetTaxRateAsync(
        Guid taxRateId,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only tax rate data (SAL-023).
/// </summary>
public sealed record TaxRateDto(
    Guid Id,
    string Code,
    decimal Rate);