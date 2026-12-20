namespace SupplyForge.Inbound.Domain;

/// <summary>
/// Goods Receipt aggregate root (INB-020 through INB-026). Created against one
/// or more purchase order lines; records received quantities per line, posts
/// inventory receipt movements through the Inventory R contract, updates PO
/// received counters through the Procurement R contract, and publishes
/// GoodsReceived via the outbox — all in one transaction (INV-025, MOD-TXN-01).
/// <para>
/// Cross-module references (PurchaseOrderId, SupplierId, WarehouseId,
/// BranchId, ProductId, line ProductId) are plain Guids with no cross-schema FK (DM-4).
/// </para>
/// </summary>
public class GoodsReceipt
{
    public Guid Id { get; set; }

    /// <summary>Document number, allocated on post (INB-020). Null while Draft.</summary>
    public string? ReceiptNumber { get; set; }

    /// <summary>Branch that owns this goods receipt (derived from warehouse).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Status string code (INB-021, DM-5).</summary>
    public string Status { get; set; } = GoodsReceiptStatus.Draft;

    /// <summary>Source expected delivery, null for a direct receipt (INB-001).</summary>
    public Guid? ExpectedDeliveryId { get; set; }

    /// <summary>Supplier making the delivery (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Delivery note reference from the supplier (INB-010).</summary>
    public string? DeliveryNote { get; set; }

    /// <summary>Carrier/vehicle identifier (INB-010).</summary>
    public string? Carrier { get; set; }

    /// <summary>Delivery timestamp (INB-010).</summary>
    public DateTimeOffset DeliveredAt { get; set; }

    /// <summary>Destination warehouse (no cross-schema FK, DM-4).</summary>
    public Guid WarehouseId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset? UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<GoodsReceiptLine> Lines { get; set; } = new List<GoodsReceiptLine>();
}

/// <summary>
/// A single line of a <see cref="GoodsReceipt"/> (INB-020): the product,
/// received quantity, and the PO line it matches. Quantity is strictly positive
/// (DM-2 scale 4).
/// </summary>
public class GoodsReceiptLine
{
    public Guid Id { get; set; }

    public Guid GoodsReceiptId { get; set; }

    /// <summary>The goods receipt this line belongs to (navigation).</summary>
    public GoodsReceipt GoodsReceipt { get; set; } = null!;

    /// <summary>Source purchase order (no cross-schema FK, DM-4).</summary>
    public Guid PurchaseOrderId { get; set; }

    /// <summary>Product received (identifier only, no cross-schema FK, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Whether this line references a matching PO line (INB-011).
    /// Set at create time by querying Procurement via IPurchaseOrderLineQuery.
    /// Unmatched lines cannot be posted/received into stock.</summary>
    public bool IsMatched { get; set; }

    /// <summary>Received quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal ReceivedQty { get; set; }

    /// <summary>Rejected quantity, scale 4 (DM-2). Updated by inspection (INB-030).</summary>
    public decimal RejectedQty { get; set; }

    /// <summary>Accepted quantity, scale 4 (DM-2). Updated by inspection (INB-030).</summary>
    public decimal AcceptedQty { get; set; }

    /// <summary>Total inspected quantity across all sessions, scale 4 (DM-2).
    /// <c>InspectedQty = AcceptedQty + RejectedQty</c> (INB-035 invariant).
    /// <c>PendingQty = ReceivedQty - InspectedQty</c> (computed, INB-035).</summary>
    public decimal InspectedQty { get; set; }

    /// <summary>Total quantity put away to Storage, scale 4 (DM-2).
    /// Updated by putaway (INB-060). <c>PendingPutawayQty = PutawayEligibleQty - PutawayQty</c>.</summary>
    public decimal PutawayQty { get; set; }

    /// <summary>Whether all putaway-eligible quantity has been moved to Storage (INB-060).</summary>
    public bool IsPutawayComplete { get; set; }

    /// <summary>Storage location where stock was put away (INB-060). Null until first putaway.</summary>
    public Guid? PutawayLocationId { get; set; }

    public string Unit { get; set; } = string.Empty;

    /// <summary>Lot identifier when lot tracking is enabled (P2).</summary>
    public string? LotNumber { get; set; }

    /// <summary>Expiry date when lot tracking is enabled (P2).</summary>
    public DateTimeOffset? ExpiryDate { get; set; }

    /// <summary>Serial number when serial tracking is enabled (P2).</summary>
    public string? SerialNumber { get; set; }

    /// <summary>Condition at receipt (INB-020).</summary>
    public string? Condition { get; set; }

    /// <summary>Destination location for this line (Quarantine if inspection required, Receiving otherwise).</summary>
    public Guid LocationId { get; set; }

    /// <summary>Unit cost at receipt, used for WAC (scale 8).</summary>
    public decimal UnitCost { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Goods receipt status string codes (INB-021, DM-5).
/// </summary>
public static class GoodsReceiptStatus
{
    public const string Draft = "Draft";
    public const string Received = "Received";
    public const string UnderInspection = "Under Inspection";
    public const string Completed = "Completed";
    public const string Cancelled = "Cancelled";
}

/// <summary>
/// An inspection session against a goods receipt (INB-032). May be partial
/// and split across multiple sessions. Status: InProgress or Completed.
/// </summary>
public class InspectionSession
{
    public Guid Id { get; set; }

    /// <summary>The goods receipt being inspected.</summary>
    public Guid GoodsReceiptId { get; set; }

    /// <summary>User performing the inspection.</summary>
    public Guid InspectorId { get; set; }

    public DateTimeOffset StartedAt { get; set; }

    public DateTimeOffset? CompletedAt { get; set; }

    /// <summary>InProgress or Completed.</summary>
    public string Status { get; set; } = "InProgress";

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<InspectionLine> Lines { get; set; } = new List<InspectionLine>();
}

/// <summary>
/// A single line within an inspection session (INB-032). Records accepted
/// and rejected quantity deltas for one GoodsReceiptLine.
/// </summary>
public class InspectionLine
{
    public Guid Id { get; set; }

    public Guid InspectionSessionId { get; set; }

    /// <summary>The goods receipt line being inspected.</summary>
    public Guid GoodsReceiptLineId { get; set; }

    /// <summary>Product being inspected (identifier only, DM-4).</summary>
    public Guid ProductId { get; set; }

    /// <summary>Quantity accepted in this session (INB-035).</summary>
    public decimal AcceptedQtyDelta { get; set; }

    /// <summary>Quantity rejected in this session (INB-035).</summary>
    public decimal RejectedQtyDelta { get; set; }

    public DateTimeOffset InspectedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// Discrepancy type codes (INB-050). Recorded against a goods receipt line when
/// what was received differs from what was expected: shortage, excess, wrong
/// item, damage, or missing docs. Each carries type, quantity, and evidence.
/// </summary>
public static class DiscrepancyType
{
    public const string Shortage = "shortage";
    public const string Excess = "excess";
    public const string WrongItem = "wrong_item";
    public const string Damage = "damage";
    public const string MissingDocs = "missing_docs";

    public static bool IsValid(string type) =>
        type == Shortage || type == Excess || type == WrongItem || type == Damage || type == MissingDocs;
}

/// <summary>
/// A discrepancy recorded against a goods receipt line (INB-050). Buyer is
/// notified through the <c>DiscrepancyRecorded</c> outbox event. Resolution
/// (reason + audit, INB-051) is tracked via ResolvedAt/ResolutionReason.
/// </summary>
public class Discrepancy
{
    public Guid Id { get; set; }

    /// <summary>The goods receipt line the discrepancy is recorded against.</summary>
    public Guid GoodsReceiptLineId { get; set; }

    /// <summary>shortage, excess, wrong_item, damage, or missing_docs.</summary>
    public string DiscrepancyType { get; set; } = string.Empty;

    /// <summary>Discrepant quantity, scale 4 (DM-2), strictly positive.</summary>
    public decimal Quantity { get; set; }

    /// <summary>Evidence supporting the discrepancy (required).</summary>
    public string Evidence { get; set; } = string.Empty;

    public DateTimeOffset DiscoveredAt { get; set; }

    /// <summary>User who discovered the discrepancy (identifier only, DM-4).</summary>
    public Guid? DiscoveredByUserId { get; set; }

    /// <summary>Branch that owns the discrepancy (derived from the GR line).</summary>
    public Guid BranchId { get; set; }

    /// <summary>When the discrepancy was resolved, null while open.</summary>
    public DateTimeOffset? ResolvedAt { get; set; }

    /// <summary>Reason for resolution (INB-051: closing PO with shortage reason + audit).</summary>
    public string? ResolutionReason { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
