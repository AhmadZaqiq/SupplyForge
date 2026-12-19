namespace SupplyForge.Inventory.Domain;

public class StockBalance
{
    public Guid ProductId { get; set; }
    public Guid WarehouseId { get; set; }
    public Guid LocationId { get; set; }
    public decimal OnHand { get; set; }

    /// <summary>
    /// Denormalized cache of active reservation quantities for this balance
    /// (D-14). Maintained in the same transaction as the <see cref="Reservation"/>
    /// ledger; equals Σ(active Reservation.Qty). Never negative, never exceeds OnHand.
    /// </summary>
    public decimal Reserved { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
    public int Version { get; set; }
    public DateTimeOffset CreatedAt { get; set; }
    public DateTimeOffset? UpdatedAt { get; set; }
}
