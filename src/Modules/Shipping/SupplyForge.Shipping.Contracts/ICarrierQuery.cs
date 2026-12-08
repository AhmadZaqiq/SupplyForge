namespace SupplyForge.Shipping.Contracts;

/// <summary>
/// Read-only query contract for carriers (MOD-2, SHP-001). Other modules (e.g.
/// Fulfillment, when it creates shipments) read a carrier through this contract
/// instead of referencing the Shipping implementation.
/// </summary>
public interface ICarrierQuery
{
    /// <summary>
    /// Returns the carrier, or null if it does not exist. Inactive carriers are
    /// still returned (callers decide whether an inactive carrier is acceptable).
    /// </summary>
    Task<CarrierDto?> GetCarrierAsync(
        Guid carrierId,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// Returns the active carrier with the given code, or null if none is active.
    /// </summary>
    Task<CarrierDto?> GetActiveCarrierByCodeAsync(
        string code,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Read-only carrier projection (SHP-001) for cross-module reads.
/// </summary>
public sealed record CarrierDto(
    Guid Id,
    string Name,
    string Code,
    string? ServiceLevels,
    string? ContactName,
    string? ContactPhone,
    string? ContactEmail,
    string? TrackingUrlPattern,
    bool IsActive,
    string IntegrationType);