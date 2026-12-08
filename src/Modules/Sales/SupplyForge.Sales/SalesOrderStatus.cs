namespace SupplyForge.Sales;

/// <summary>
/// Sales Order status string codes (SAL-031, DM-5). A3 implements Draft creation
/// only; Confirm and later transitions are blocked on stock reservation
/// (INV-021/D-14) and the credit override contract (SAL-061/OD-05/ADR-019).
/// </summary>
public static class SalesOrderStatus
{
    public const string Draft = "Draft";

    public const string Confirmed = "Confirmed";

    public const string InFulfillment = "In Fulfillment";

    public const string PartiallyShipped = "Partially Shipped";

    public const string Shipped = "Shipped";

    public const string Delivered = "Delivered";

    public const string Closed = "Closed";

    public const string Cancelled = "Cancelled";
}