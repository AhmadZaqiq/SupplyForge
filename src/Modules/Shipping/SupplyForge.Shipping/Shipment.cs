namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-010: one shipment per DispatchId, created in a post-commit transaction
/// by the Fulfillment <c>ShipmentDispatched</c> outbox consumer (TD-10).
/// <see cref="DispatchId"/> is unique: a duplicate delivery returns the existing
/// shipment, a conflicting payload for the same DispatchId is rejected.
/// Multiple shipments per Sales Order are allowed (partial dispatches).
/// Branch-owned (BRN-010): writes outside the caller's scope fail closed and an
/// EF global query filter hides out-of-scope rows.
/// </summary>
public class Shipment
{
    public Guid Id { get; set; }

    /// <summary>The Fulfillment dispatch that produced this shipment (unique).</summary>
    public Guid DispatchId { get; set; }

    public Guid SalesOrderId { get; set; }

    public Guid BranchId { get; set; }

    public Guid CustomerId { get; set; }

    public Guid FulfillmentOrderId { get; set; }

    public Guid? CarrierId { get; set; }

    /// <summary>SHP-011: tracking number (from dispatch or entered manually).</summary>
    public string? TrackingNumber { get; set; }

    public ShipmentStatus Status { get; set; } = ShipmentStatus.Created;

    /// <summary>When the dispatch committed (outbox envelope OccurredAt).</summary>
    public DateTimeOffset DispatchedAt { get; set; }

    /// <summary>SHP-023: expected delivery date for overdue-exception detection.</summary>
    public DateTimeOffset? ExpectedDeliveryDate { get; set; }

    /// <summary>SHP-013: estimated shipping cost (USD, scale 2). Never affects stock value.</summary>
    public decimal? EstimatedCost { get; set; }

    /// <summary>SHP-013: actual shipping cost (USD, scale 2).</summary>
    public decimal? ActualCost { get; set; }

    /// <summary>SHP-013: true bills the customer; false records it as expense (not GL).</summary>
    public bool BillToCustomer { get; set; }

    /// <summary>SHP-030: delivery evidence — when it was handed over.</summary>
    public DateTimeOffset? DeliveredAt { get; set; }

    /// <summary>SHP-030: delivery evidence — who received the shipment.</summary>
    public string? DeliveryProofName { get; set; }

    /// <summary>SHP-030: delivery evidence — proof reference (signature/photo note).</summary>
    public string? DeliveryProofReference { get; set; }

    /// <summary>SHP-032: why the delivery attempt failed.</summary>
    public string? DeliveryFailureReason { get; set; }

    /// <summary>SHP-032: scheduled next delivery attempt (null when returned).</summary>
    public DateTimeOffset? NextRetryDate { get; set; }

    /// <summary>SHP-023: why the shipment is flagged Exception.</summary>
    public string? ExceptionReason { get; set; }

    /// <summary>Why the shipment was cancelled before pickup.</summary>
    public string? CancelReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    /// <summary>Optimistic-concurrency token (DM-3 / ADR-006).</summary>
    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<ShipmentLine> Lines { get; set; } = new List<ShipmentLine>();
}
