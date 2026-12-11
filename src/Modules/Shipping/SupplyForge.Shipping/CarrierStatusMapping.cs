namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-022: carrier-specific → common status mapping row. Company-wide master
/// data (not branch-owned). <see cref="CarrierCode"/> "*" is the global
/// fallback matched when no carrier-specific row exists.
/// </summary>
public class CarrierStatusMapping
{
    public Guid Id { get; set; }

    public string CarrierCode { get; set; } = string.Empty;

    public string CarrierStatusCode { get; set; } = string.Empty;

    public ShipmentStatus CommonStatus { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }
}
