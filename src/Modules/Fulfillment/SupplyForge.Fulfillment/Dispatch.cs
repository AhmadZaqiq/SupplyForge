namespace SupplyForge.Fulfillment;

/// <summary>
/// A committed dispatch (FUL-030…035). The dispatch <see cref="Id"/> is the
/// DispatchId also keyed by Finance invoice generation (FUL-036, P1B) and by
/// the <c>ShipmentDispatched</c> outbox event (FUL-032). Carries
/// <c>DispatchStatus</c> only — never invoice financial status (FUL-035).
/// </summary>
public class Dispatch
{
    public Guid Id { get; set; }

    public Guid FulfillmentOrderId { get; set; }

    public Guid SalesOrderId { get; set; }

    /// <summary>Selling branch that owns the demand (BRN-010).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Customer snapshot from the Sales Order (for the dispatch event payload).</summary>
    public Guid CustomerId { get; set; }

    /// <summary>Carrier chosen at dispatch (manual OK, FUL-030); null when not specified.</summary>
    public Guid? CarrierId { get; set; }

    /// <summary>Tracking number entered by hand when known (SHP-011 manual path).</summary>
    public string? TrackingNumber { get; set; }

    /// <summary>Always "Dispatched" once committed (FUL-035/FUL-036).</summary>
    public string Status { get; set; } = "Dispatched";

    public DateTimeOffset DispatchedAt { get; set; }

    public Guid? DispatchedByUserId { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public List<DispatchLine> Lines { get; set; } = [];
}

/// <summary>Quantities dispatched per Sales Order line (partial dispatch allowed, FUL-033).</summary>
public class DispatchLine
{
    public Guid Id { get; set; }

    public Guid DispatchId { get; set; }

    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    public decimal Qty { get; set; }

    public Dispatch? Dispatch { get; set; }
}
