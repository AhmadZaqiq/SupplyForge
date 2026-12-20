namespace SupplyForge.Shipping.Domain;

/// <summary>
/// One dispatched line carried by a shipment (SHP-010), copied from the
/// <c>ShipmentDispatched</c> payload at creation. References Sales order lines
/// and products by id only (no cross-module FK, MOD-1).
/// </summary>
public class ShipmentLine
{
    public Guid Id { get; set; }

    public Guid ShipmentId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    public decimal Qty { get; set; }

    public Shipment? Shipment { get; set; }
}
