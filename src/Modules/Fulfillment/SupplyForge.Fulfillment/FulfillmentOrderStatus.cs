namespace SupplyForge.Fulfillment;

/// <summary>
/// Fulfillment order lifecycle states (FUL-002). String codes on the entity
/// (DM-5), mirroring the Sales status pattern.
/// </summary>
public static class FulfillmentOrderStatus
{
    public const string Pending = "Pending";

    public const string Released = "Released";

    public const string Picking = "Picking";

    public const string Picked = "Picked";

    public const string Packing = "Packing";

    public const string Packed = "Packed";

    public const string ReadyForDispatch = "Ready for Dispatch";

    public const string Dispatched = "Dispatched";

    public const string Cancelled = "Cancelled";
}
