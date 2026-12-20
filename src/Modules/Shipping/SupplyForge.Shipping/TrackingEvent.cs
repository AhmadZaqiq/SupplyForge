namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-020: one carrier tracking event on a shipment's timeline. The tuple
/// (ShipmentId, OccurredAt, CarrierCode, CarrierStatusCode) is unique, so
/// duplicate deliveries are idempotent (SHP-021) and out-of-order events are
/// appended without regressing the shipment status.
/// <see cref="BranchId"/> is denormalized from the parent shipment so the
/// branch query filter can hide events of out-of-scope shipments (BRN-011).
/// </summary>
public class TrackingEvent
{
    public Guid Id { get; set; }

    public Guid ShipmentId { get; set; }

    public Guid BranchId { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public string? Location { get; set; }

    /// <summary>Carrier code as reported on the event (SHP-020).</summary>
    public string CarrierCode { get; set; } = string.Empty;

    /// <summary>Carrier-specific status code/text as reported (mapped via SHP-022).</summary>
    public string CarrierStatusCode { get; set; } = string.Empty;

    /// <summary>The common status this event mapped to (SHP-022), at recording time.</summary>
    public ShipmentStatus MappedStatus { get; set; }

    public DateTimeOffset CreatedAt { get; set; }
}
