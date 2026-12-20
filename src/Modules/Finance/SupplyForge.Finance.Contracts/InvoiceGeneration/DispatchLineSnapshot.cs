namespace SupplyForge.Finance.Contracts.InvoiceGeneration;

/// <summary>
/// FIN-020 (P1B): One dispatched line's frozen pricing snapshot, carried on
/// the <c>ShipmentDispatched</c> event payload (design note, PRD module map:
/// Finance persists the dispatch snapshot from the payload; it never calls
/// Fulfillment or Sales contracts for it). Values come from the frozen
/// Sales Order line at dispatch time (FIN-021).
/// </summary>
public sealed record DispatchLineSnapshot(
    Guid SalesOrderLineId,
    Guid ProductId,
    decimal Qty,
    decimal UnitPrice,
    decimal Discount,
    decimal TaxRate,
    decimal SalesOrderQty = 0m,
    decimal SalesOrderNetAmount = 0m,
    decimal SalesOrderTaxAmount = 0m,
    decimal SalesOrderTotalAmount = 0m);
