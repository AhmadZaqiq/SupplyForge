namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-022 (P1B): Customer invoice (AR) statuses. Overdue is **derived**
/// from <see cref="CustomerInvoice.DueDate"/> (see
/// <see cref="CustomerInvoice.IsOverdue"/>), never stored (FIN-022).
/// </summary>
public enum CustomerInvoiceStatus
{
    Draft,
    Issued,
    PartiallyPaid,
    Paid,
    Void,
}

/// <summary>
/// FIN-020/FIN-021/FIN-022 (P1B): Customer invoice (AR), created from a
/// dispatch at frozen Sales Order prices. At most one invoice per dispatch
/// (FIN-028; unique <see cref="DispatchId"/> index). Once Issued, an invoice
/// is immutable (FIN-023); corrections go through credit notes (FIN-025).
/// Owned by Finance — no other module reads or writes this table (MOD-1).
/// </summary>
public class CustomerInvoice
{
    public Guid Id { get; set; }

    /// <summary>Document number allocated at creation (ADR-005 sequence).</summary>
    public string InvoiceNumber { get; set; } = string.Empty;

    /// <summary>The dispatch this invoice was generated from (FIN-020; unique, FIN-028).</summary>
    public Guid DispatchId { get; set; }

    /// <summary>The frozen Sales Order the dispatched goods belong to (FIN-026).</summary>
    public Guid SalesOrderId { get; set; }

    /// <summary>Owning (selling) branch, from the Sales Order (FIN-045).</summary>
    public Guid BranchId { get; set; }

    public Guid CustomerId { get; set; }

    /// <summary>Invoice date (dispatch date for auto-generated invoices, D8).</summary>
    public DateTimeOffset InvoiceDate { get; set; }

    /// <summary>Due date derived from payment terms (FIN-021); null when not derivable.</summary>
    public DateTimeOffset? DueDate { get; set; }

    /// <summary>Sum of line net amounts (FIN-CALC-08).</summary>
    public decimal Subtotal { get; set; }

    /// <summary>Sum of line tax amounts (FIN-CALC-08).</summary>
    public decimal TaxAmount { get; set; }

    /// <summary>Optional shipping charge (FIN-021); 0 in P1 (no source amount).</summary>
    public decimal ShippingAmount { get; set; }

    /// <summary>Subtotal + TaxAmount + ShippingAmount.</summary>
    public decimal TotalAmount { get; set; }

    public CustomerInvoiceStatus Status { get; set; } = CustomerInvoiceStatus.Draft;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<CustomerInvoiceLine> Lines { get; set; } = new List<CustomerInvoiceLine>();

    /// <summary>
    /// FIN-022: overdue is derived, never stored — an Issued or
    /// PartiallyPaid invoice whose due date has passed.
    /// </summary>
    public bool IsOverdue(DateTimeOffset asOf) =>
        DueDate is { } due
        && due < asOf
        && Status is CustomerInvoiceStatus.Issued or CustomerInvoiceStatus.PartiallyPaid;

    /// <summary>
    /// FIN-025/FIN-CALC-14: open balance = total − payment allocations −
    /// applied credit notes. Raw result: negative means the customer has
    /// credit (only possible when a credit note lands on a Paid invoice —
    /// the INC2 service validates caps before persisting).
    /// </summary>
    public decimal OpenBalance(decimal allocatedTotal, decimal creditNotesTotal) =>
        TotalAmount - allocatedTotal - creditNotesTotal;

    /// <summary>
    /// FIN-025 owner amendment (2026-12-15): when payments + credit notes
    /// cover the total (open balance exactly 0) an Issued/PartiallyPaid
    /// invoice becomes Paid — balance 0 must never show PartiallyPaid.
    /// Forward-only (FIN-022): any other coverage leaves the status
    /// unchanged, and Paid/Void/Draft never move here.
    /// </summary>
    public CustomerInvoiceStatus StatusAfterCoverage(decimal allocatedTotal, decimal creditNotesTotal) =>
        Status is CustomerInvoiceStatus.Issued or CustomerInvoiceStatus.PartiallyPaid
        && OpenBalance(allocatedTotal, creditNotesTotal) == 0m
            ? CustomerInvoiceStatus.Paid
            : Status;
}

/// <summary>
/// FIN-020/FIN-021 (P1B): One customer invoice line, priced from the frozen
/// Sales Order line for the dispatched quantity only (FIN-020b, FIN-CALC-06).
/// </summary>
public class CustomerInvoiceLine
{
    public Guid Id { get; set; }

    public Guid InvoiceId { get; set; }

    /// <summary>The frozen Sales Order line this invoice line derives from.</summary>
    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    /// <summary>Dispatched quantity invoiced on this line.</summary>
    public decimal Qty { get; set; }

    /// <summary>Frozen unit price from the Sales Order line (FIN-021).</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>Line discount amount for the invoiced quantity (FIN-021).</summary>
    public decimal Discount { get; set; }

    /// <summary>Frozen tax rate percent from the Sales Order line (FIN-021).</summary>
    public decimal TaxRate { get; set; }

    /// <summary>Net amount = Round(Qty × UnitPrice − Discount) (FIN-CALC-06).</summary>
    public decimal NetAmount { get; set; }

    /// <summary>Tax amount = Round(NetAmount × TaxRate / 100) (FIN-CALC-06).</summary>
    public decimal TaxAmount { get; set; }

    /// <summary>NetAmount + TaxAmount (FIN-CALC-06).</summary>
    public decimal TotalAmount { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
