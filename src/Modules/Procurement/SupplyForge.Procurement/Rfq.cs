namespace SupplyForge.Procurement;

/// <summary>
/// Request for Quotation aggregate root (PRC-020, PRC-021). Created from an
/// approved requisition or directly (PRC-023 skip-RFQ rule). One or more
/// suppliers are invited to quote; each quote carries price, qty, lead time,
/// validity and terms (PRC-022).
/// <para>
/// Cross-module references (BranchId, DestinationWarehouseId, line ProductId,
/// SupplierId) are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class Rfq
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on Send (PRC-021). Null while Draft.</summary>
    public string? RfqNumber { get; set; }

    /// <summary>Branch that owns this RFQ (derived from DestinationWarehouseId, DM-1).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (PRC-021, DM-5).</summary>
    public string Status { get; set; } = RfqStatus.Draft;

    /// <summary>Source requisition, null for a direct RFQ (PRC-020).</summary>
    public Guid? SourceRequisitionId { get; set; }

    /// <summary>Deadline for supplier quotes (PRC-020).</summary>
    public DateTimeOffset Deadline { get; set; }

    /// <summary>Justification for creating this RFQ (PRC-020).</summary>
    public string Justification { get; set; } = string.Empty;

    /// <summary>Destination warehouse the RFQ is for (no cross-schema FK, DM-4).</summary>
    public Guid DestinationWarehouseId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<RfqLine> Lines { get; set; } = new List<RfqLine>();
    public ICollection<Quote> Quotes { get; set; } = new List<Quote>();
}

/// <summary>
/// A single line of an <see cref="Rfq"/> (PRC-020): the product, quantity,
/// unit and (optional) needed-by date. Quantity is strictly positive
/// (DM-2 scale 4).
/// </summary>
public class RfqLine
{
    public Guid Id { get; set; }

    public Guid RfqId { get; set; }

    /// <summary>Product being quoted (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal Qty { get; set; }

    public string Unit { get; set; } = string.Empty;

    public DateTimeOffset? NeededBy { get; set; }
}

/// <summary>
/// Request for Quotation status string codes (PRC-021, DM-5).
/// </summary>
public static class RfqStatus
{
    public const string Draft = "Draft";
    public const string Sent = "Sent";
    public const string ReceivingQuotes = "ReceivingQuotes";
    public const string Closed = "Closed";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// Supplier quote (PRC-022): price, qty, lead time, validity and terms for
/// an RFQ. No supplier portal — quotes are entered by a buyer.
/// </summary>
public class Quote
{
    public Guid Id { get; set; }

    public Guid RfqId { get; set; }

    /// <summary>Parent RFQ (no cross-schema FK, DM-4).</summary>
    public Rfq? Rfq { get; set; }

    /// <summary>Supplier being quoted (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Quoted unit price, scale 4 (DM-2).</summary>
    public decimal Price { get; set; }

    /// <summary>Quoted quantity, scale 4 (DM-2).</summary>
    public decimal Qty { get; set; }

    /// <summary>Quoted lead time in days.</summary>
    public int LeadTimeDays { get; set; }

    /// <summary>Quote validity expiry.</summary>
    public DateTimeOffset ValidUntil { get; set; }

    /// <summary>Commercial terms (free text).</summary>
    public string Terms { get; set; } = string.Empty;

    /// <summary>Status string code (PRC-022, DM-5).</summary>
    public string Status { get; set; } = QuoteStatus.Received;

    public DateTimeOffset ReceivedAt { get; set; }

    public DateTimeOffset? AcceptedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<QuoteLine> Lines { get; set; } = new List<QuoteLine>();
}

/// <summary>
/// A single line of a <see cref="Quote"/> (PRC-022).
/// </summary>
public class QuoteLine
{
    public Guid Id { get; set; }

    public Guid QuoteId { get; set; }

    /// <summary>Product being quoted (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Quoted quantity, scale 4 (DM-2).</summary>
    public decimal Qty { get; set; }

    public string Unit { get; set; } = string.Empty;
}

/// <summary>
/// Quote status string codes (PRC-022, DM-5).
/// </summary>
public static class QuoteStatus
{
    public const string Received = "Received";
    public const string Accepted = "Accepted";
    public const string Rejected = "Rejected";
    public const string Expired = "Expired";
}

/// <summary>
/// Purchase Order aggregate root (PRC-050, PRC-051). Created from an awarded
/// quote, an approved requisition, or directly (permission-gated). Lines track
/// product, qty, unit, price, tax, expected date and destination warehouse.
/// Totals are in base currency.
/// <para>
/// Cross-module references (BranchId, DestinationWarehouseId, line ProductId,
/// SupplierId) are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class PurchaseOrder
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on Send (PRC-052). Null while Draft/PendingApproval.</summary>
    public string? PoNumber { get; set; }

    /// <summary>Branch that owns this PO (derived from DestinationWarehouseId, DM-1).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (PRC-051, DM-5).</summary>
    public string Status { get; set; } = PurchaseOrderStatus.Draft;

    /// <summary>Source: award, requisition, or direct (PRC-050).</summary>
    public string Source { get; set; } = string.Empty;

    /// <summary>Source document id (award/requisition), null for direct PO.</summary>
    public Guid? SourceDocumentId { get; set; }

    /// <summary>Supplier the PO is issued to (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Expected delivery date (PRC-050).</summary>
    public DateTimeOffset ExpectedDate { get; set; }

    /// <summary>Computed late flag: ExpectedDate is past and the PO is not yet
    /// fully received, closed, cancelled or rejected (PRC-057). Not persisted.</summary>
    public bool IsLate =>
        ExpectedDate < DateTimeOffset.UtcNow &&
        Status != PurchaseOrderStatus.Received &&
        Status != PurchaseOrderStatus.Closed &&
        Status != PurchaseOrderStatus.Cancelled &&
        Status != PurchaseOrderStatus.Rejected;

    /// <summary>Justification for creating this PO (PRC-050).</summary>
    public string Justification { get; set; } = string.Empty;

    /// <summary>Revision number; 0 for initial, incremented on each change after send (PRC-053).</summary>
    public int RevisionNumber { get; set; }

    /// <summary>When the PO was sent to the supplier (PRC-052). Null until sent.</summary>
    public DateTimeOffset? SentAt { get; set; }

    /// <summary>Destination warehouse the PO is for (no cross-schema FK, DM-4).</summary>
    public Guid DestinationWarehouseId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<PurchaseOrderLine> Lines { get; set; } = new List<PurchaseOrderLine>();
}

/// <summary>
/// A single line of a <see cref="PurchaseOrder"/> (PRC-050, PRC-055).
/// Tracks ordered, received, rejected and invoiced quantities (invoiced
/// counter is populated at B2 via PRC-055 activation).
/// </summary>
public class PurchaseOrderLine
{
    public Guid Id { get; set; }

    public Guid PurchaseOrderId { get; set; }

    /// <summary>Product being ordered (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Ordered quantity, scale 4 (DM-2).</summary>
    public decimal OrderedQty { get; set; }

    public string Unit { get; set; } = string.Empty;

    /// <summary>Quoted unit price, scale 4 (DM-2).</summary>
    public decimal Price { get; set; }

    /// <summary>Tax amount, scale 4 (DM-2).</summary>
    public decimal Tax { get; set; }

    /// <summary>Expected delivery date for this line (PRC-050).</summary>
    public DateTimeOffset ExpectedDate { get; set; }

    /// <summary>Destination warehouse (no cross-schema FK, DM-4).</summary>
    public Guid DestinationWarehouseId { get; set; }

    /// <summary>Received quantity, scale 4 (DM-2). Updated by Goods Receipt (INB-020).</summary>
    public decimal ReceivedQty { get; set; }

    /// <summary>Rejected quantity, scale 4 (DM-2). Updated by Inspection (INB-030).</summary>
    public decimal RejectedQty { get; set; }

    /// <summary>Over-receipt tolerance percent (PRC-056, INB-023). Default 0m:
    /// any received qty above ordered qty is blocked. Scale 2 (percent).</summary>
    public decimal TolerancePercent { get; set; }

    /// <summary>Invoiced quantity, scale 4 (DM-2). Populated by Finance at B2 (PRC-055).</summary>
    public decimal InvoicedQty { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Purchase Order status string codes (PRC-051, DM-5).
/// A2-2 B2 implements approval transitions: Draft → PendingApproval → Approved/Rejected.
/// Approval itself is blocked on ADR-007 (PRC-003).
/// </summary>
public static class PurchaseOrderStatus
{
    public const string Draft = "Draft";
    public const string PendingApproval = "PendingApproval";
    public const string Approved = "Approved";
    public const string Sent = "Sent";
    public const string PartiallyReceived = "PartiallyReceived";
    public const string Received = "Received";
    public const string Closed = "Closed";
    public const string Cancelled = "Cancelled";
    public const string Rejected = "Rejected";
}

/// <summary>
/// Tracks expected date changes on a purchase order (PRC-057). Each time the
/// PO-level ExpectedDate is revised, a history row records the old and new
/// values. The late flag (PRC-057) is computed on PurchaseOrder.IsLate.
/// </summary>
public class PurchaseOrderExpectedDateHistory
{
    public Guid Id { get; set; }

    /// <summary>PO whose expected date changed (no cross-schema FK, DM-4).</summary>
    public Guid PurchaseOrderId { get; set; }

    /// <summary>Expected date before the change; null for initial value.</summary>
    public DateTimeOffset? OldExpectedDate { get; set; }

    /// <summary>Expected date after the change.</summary>
    public DateTimeOffset NewExpectedDate { get; set; }

    /// <summary>Reason for the change (PRC-057).</summary>
    public string Reason { get; set; } = string.Empty;

    public DateTimeOffset ChangedAt { get; set; }

    /// <summary>User who made the change (identifier only, DM-4).</summary>
    public Guid? ChangedByUserId { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
