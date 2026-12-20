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

    /// <summary>Read shipments, timelines and carrier mappings (SHP-010…022). SHIP-1 agent default.</summary>
    public const string ShipmentRead = "shipping.shipment.read";

    /// <summary>
    /// Execute shipment lifecycle commands: manual tracking data/events,
    /// delivery confirmation/failure, cancel, costs, status mappings and the
    /// overdue sweep (SHP-011…032). SHIP-1 agent default.
    /// </summary>
    public const string ShipmentManage = "shipping.shipment.manage";
}