namespace SupplyForge.Inventory.Contracts.Incoming;

/// <summary>
/// Outbox payload published by Procurement when a Purchase Order is sent
/// (PurchaseOrderSent). Opens the incoming projection (INV-063): one projection
/// row per PO line, keyed by the PO id and the line's product/warehouse.
///
/// The PRD ties the open transition to PO "Approval"; ADR-007 (approval engine)
/// is not wired, so the Sent transition (Draft/PendingApproval -&gt; Sent, PRC-052)
/// is the operational "ordered/expected" signal that opens the projection.
/// JSON is published camelCase and deserialized case-insensitively.
/// </summary>
public sealed record PurchaseOrderSentV1(
    Guid PoId,
    string BranchId,
    DateTimeOffset ExpectedDate,
    IReadOnlyList<PurchaseOrderLineV1> Lines);

public sealed record PurchaseOrderLineV1(
    Guid ProductId,
    Guid DestinationWarehouseId,
    decimal OrderedQty,
    decimal ReceivedQty,
    decimal? UnitPrice);

/// <summary>
/// Outbox payload published by Procurement when a Purchase Order is cancelled
/// (PurchaseOrderCancelled). Clears the incoming projection for the PO (INV-063).
/// </summary>
public sealed record PurchaseOrderCancelledV1(
    Guid PoId,
    string BranchId);

/// <summary>
/// Outbox payload published by Procurement when a PO expected date is revised
/// (PurchaseOrderExpectedDateRevised). Adjusts the expected date on the PO's
/// incoming rows (INV-063).
/// </summary>
public sealed record PurchaseOrderExpectedDateRevisedV1(
    Guid PoId,
    string BranchId,
    DateTimeOffset NewExpectedDate);