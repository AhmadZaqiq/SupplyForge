namespace SupplyForge.MasterData.Contracts.Warehouse;

/// <summary>
/// Warehouse read DTO (Master Data owns warehouse master data, MOD-2).
/// </summary>
/// <param name="Id">Warehouse id.</param>
/// <param name="Code">Human-readable code, unique company-wide.</param>
/// <param name="Name">Warehouse name.</param>
/// <param name="BranchId">Branch that owns the warehouse.</param>
/// <param name="IsActive">Inactive warehouses are deactivated, not deleted.</param>
public sealed record WarehouseDto(Guid Id, string Code, string Name, Guid BranchId, bool IsActive);

/// <summary>
/// Query contract for listing the warehouses of a branch (SAL-044 warehouse
/// selection). Master Data defines the port; MasterData.Infrastructure
/// implements it. Results are ordered by Code, then Id, so selection over
/// ties is deterministic.
/// </summary>
public interface IWarehouseQuery
{
    /// <summary>
    /// Returns every warehouse owned by <paramref name="branchId"/>, active
    /// and inactive, ordered by (Code, Id).
    /// </summary>
    Task<IReadOnlyList<WarehouseDto>> GetWarehousesByBranchAsync(
        Guid branchId,
        CancellationToken cancellationToken = default);
}
