namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-001: how a carrier is integrated. P1 supports <see cref="Manual"/> only
/// (tracking number entered by hand, SHP-011); <see cref="Automated"/> adapters
/// are P2. The value is persisted so a later P2 adapter can be enabled without a
/// schema change, but P1 never creates an <see cref="Automated"/> carrier.
/// </summary>
public enum CarrierIntegrationType
{
    Manual = 1,
    Automated = 2,
}