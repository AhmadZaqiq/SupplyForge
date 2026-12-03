namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-001 / FIN-004: Supplier invoice financial statuses — distinct from
/// InvoiceGeneration processing status (NotStarted/Pending/Succeeded/Failed/Skipped).
/// </summary>
public enum SupplierInvoiceStatus
{
    Draft,
    Matched,
    Mismatch,
    Approved,
    PartiallyPaid,
    Paid,
    Disputed,
    Cancelled,
}

/// <summary>
/// FIN-003: Three-way match result per invoice line.
/// </summary>
public enum InvoiceLineMatchStatus
{
    Unmatched,
    Matched,
    Mismatch,
}

/// <summary>
/// FIN-001 (P1B): Supplier invoice record. Links to PO/receipts; branch from
/// operational link. Owned by Finance — no other module reads or writes this table.
/// </summary>
public class SupplierInvoice
{
    public Guid Id { get; set; }

    /// <summary>The supplier issuing this invoice.</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Supplier's invoice number. Unique per supplier (FIN-002).</summary>
    public string InvoiceNumber { get; set; } = string.Empty;

    public DateTimeOffset InvoiceDate { get; set; }

    public DateTimeOffset DueDate { get; set; }

    public decimal TaxAmount { get; set; }

    public decimal TotalAmount { get; set; }

    /// <summary>Owning branch — from the linked PO/receipt operational document.</summary>
    public Guid BranchId { get; set; }

    public SupplierInvoiceStatus Status { get; set; } = SupplierInvoiceStatus.Draft;

    /// <summary>Link to source purchase order (optional, for three-way match).</summary>
    public Guid? PoId { get; set; }

    /// <summary>Link to source goods receipt (optional, for three-way match).</summary>
    public Guid? ReceiptId { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<SupplierInvoiceLine> Lines { get; set; } = new List<SupplierInvoiceLine>();
}

/// <summary>
/// FIN-001: Supplier invoice line — carries price, discount, tax from the
/// linked PO lines (frozen at invoice time).
/// </summary>
public class SupplierInvoiceLine
{
    public Guid Id { get; set; }

    public Guid InvoiceId { get; set; }

    public Guid ProductId { get; set; }

    public decimal Qty { get; set; }

    public decimal UnitPrice { get; set; }

    public decimal Discount { get; set; }

    public decimal Tax { get; set; }

    public decimal LineTotal { get; set; }

    /// <summary>Link to the specific PO line matched (FIN-003).</summary>
    public Guid? PoLineId { get; set; }

    /// <summary>Link to the specific goods receipt line matched (FIN-003).</summary>
    public Guid? ReceiptLineId { get; set; }

    /// <summary>Three-way match result per line (FIN-003).</summary>
    public InvoiceLineMatchStatus MatchStatus { get; set; } = InvoiceLineMatchStatus.Unmatched;

    /// <summary>Human-readable reason when match status is Mismatch (FIN-003, FIN-005).</summary>
    public string? MatchReason { get; set; }

    /// <summary>Whether invoice unit price matches PO price within tolerance.</summary>
    public bool IsPriceMatch { get; set; }

    /// <summary>Whether invoice qty matches accepted received qty within tolerance.</summary>
    public bool IsQtyMatch { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
