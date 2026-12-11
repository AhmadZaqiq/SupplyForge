namespace SupplyForge.Sales.Contracts;

/// <summary>
/// Sales Order status codes for cross-module consumers (SAL-031, DM-5).
/// The authoritative constants live in the Sales domain
/// (<c>SupplyForge.Sales.SalesOrderStatus</c>); this Contracts mirror exists
/// so other modules can compare <see cref="SalesOrderSummaryDto.Status"/>
/// values without referencing the Sales domain assembly (MOD-2).
/// </summary>
public static class SalesOrderStatusCodes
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
