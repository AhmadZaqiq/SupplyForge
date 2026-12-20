namespace SupplyForge.Fulfillment.Contracts;

/// <summary>
/// Fulfillment permission codes (PLT-020 catalogue). Kept in Contracts so both
/// the Host policy wiring and the Fulfillment services reference one source of
/// truth (module.action), matching the Shipping/Finance pattern. Catalogue
/// rows are seeded at Host startup (no migration); role grants follow the
/// most-restrictive agent default (Company Administrator only — owner review).
/// </summary>
public static class FulfillmentPermissionCodes
{
    /// <summary>Read fulfillment orders and pick lists (FUL-001/FUL-010).</summary>
    public const string Read = "fulfillment.read";

    /// <summary>Claim, pick and short-pick warehouse work (FUL-011…014).</summary>
    public const string PickExecute = "fulfillment.pick.execute";

    /// <summary>Pack and dispatch shipments (FUL-020…035).</summary>
    public const string DispatchExecute = "fulfillment.dispatch.execute";
}
