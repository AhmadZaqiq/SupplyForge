namespace SupplyForge.Shipping.Contracts;

/// <summary>
/// Shipping permission codes (PLT-020 catalogue). Kept in Contracts so both the
/// Host policy wiring and the Shipping services reference one source of truth
/// (module.permission.action), matching the Finance permission pattern.
/// </summary>
public static class ShippingPermissionCodes
{
    /// <summary>Create, edit or deactivate a carrier master record (SHP-001).</summary>
    public const string CarrierManage = "shipping.carrier.manage";
}