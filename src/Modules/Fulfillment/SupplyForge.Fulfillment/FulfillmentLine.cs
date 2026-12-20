namespace SupplyForge.Fulfillment;

/// <summary>
/// One pick-list line (FUL-010): the reserved quantity of a Sales Order line at
/// a storage location, with pick progress. <see cref="QtyPicked"/> mirrors the
/// picked-reserved quantity Inventory tracks on the Reservation (INV-024);
/// <see cref="QtyShort"/> is the short-pick remainder returned to backorder
/// (FUL-013).
/// </summary>
public class FulfillmentLine
{
    public Guid Id { get; set; }

    public Guid FulfillmentOrderId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    public Guid WarehouseId { get; set; }

    /// <summary>Storage location the stock is reserved at.</summary>
    public Guid LocationId { get; set; }

    /// <summary>Location code snapshot for the pick path sorting (FUL-010).</summary>
    public string LocationCode { get; set; } = string.Empty;

    /// <summary>Reserved quantity when the pick task was created.</summary>
    public decimal QtyReserved { get; set; }

    public decimal QtyPicked { get; set; }

    public decimal QtyShort { get; set; }

    /// <summary>Short-pick reason (FUL-013); null when fully picked.</summary>
    public string? ShortReason { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public FulfillmentOrder? FulfillmentOrder { get; set; }
}
