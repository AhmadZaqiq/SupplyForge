namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-027: Invoice generation processing status — distinct from the CustomerInvoice
/// financial lifecycle (Draft/Issued/PartiallyPaid/Paid/Overdue/Void).
/// </summary>
public enum InvoiceGenerationStatus
{
    NotStarted,
    Pending,
    Succeeded,
    Failed,
    Skipped,
    AwaitingInvoice
}

/// <summary>
/// FIN-028: Exactly one InvoiceGeneration row per DispatchId. Retries update the
/// same row; never a second generation row or invoice after Succeeded.
/// </summary>
public class InvoiceGeneration
{
    public Guid Id { get; set; }

    /// <summary>The dispatch this generation is for. Unique (FIN-028).</summary>
    public Guid DispatchId { get; set; }

    /// <summary>The source sales order.</summary>
    public Guid SalesOrderId { get; set; }

    /// <summary>Owning branch (from SO).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Customer being invoiced.</summary>
    public Guid CustomerId { get; set; }

    /// <summary>
    /// FIN-020 (INC3): dispatch timestamp carried on the event payload and
    /// persisted at creation; the source of the invoice date. Null on
    /// pre-enrichment (legacy) rows.
    /// </summary>
    public DateTimeOffset? DispatchedAt { get; set; }

    public InvoiceGenerationStatus Status { get; set; } = InvoiceGenerationStatus.NotStarted;

    /// <summary>Required when Status == Skipped (FIN-029a).</summary>
    public string? SkipReason { get; set; }

    /// <summary>Required when Status == Skipped (FIN-029a).</summary>
    public string? SkipComment { get; set; }

    /// <summary>Set when Status == Succeeded (links to the issued CustomerInvoice).</summary>
    public Guid? CustomerInvoiceId { get; set; }

    /// <summary>
    /// FIN-027 invariant: Succeeded is terminal and is only reachable with a
    /// linked CustomerInvoice. Throws when <see cref="CustomerInvoiceId"/> is
    /// null instead of silently recording a false success. The database CHECK
    /// `CK_InvoiceGeneration_Succeeded_HasInvoice` enforces the same rule at
    /// the SQL level (FIN-020 INC1 migration, owner decision D7).
    /// </summary>
    public void MarkSucceeded()
    {
        if (CustomerInvoiceId is null)
        {
            throw new InvalidOperationException(
                "InvoiceGeneration cannot transition to Succeeded without a CustomerInvoiceId (FIN-027).");
        }

        Status = InvoiceGenerationStatus.Succeeded;
        UpdatedAt = DateTimeOffset.UtcNow;
    }

    /// <summary>
    /// Links the issued CustomerInvoice and marks the generation Succeeded
    /// (FIN-027). Empty invoice id is treated as missing and rejected by
    /// <see cref="MarkSucceeded()"/>.
    /// </summary>
    public void MarkSucceeded(Guid customerInvoiceId)
    {
        CustomerInvoiceId = customerInvoiceId == Guid.Empty ? null : customerInvoiceId;
        MarkSucceeded();
    }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-028 design note: child history table keyed by InvoiceGenerationId; no
/// DispatchId uniqueness on attempts.
/// </summary>
public class InvoiceGenerationAttempt
{
    public Guid Id { get; set; }

    public Guid InvoiceGenerationId { get; set; }

    public int AttemptNumber { get; set; }

    public string Status { get; set; } = string.Empty; // Succeeded / Failed

    public string? Error { get; set; }

    public DateTimeOffset OccurredAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-020 (P1B): Dispatch-line snapshot persisted on the InvoiceGeneration
/// row from the `ShipmentDispatched` event payload (design note, PRD module
/// map: Finance persists the dispatch snapshot; it never calls Fulfillment
/// or Sales contracts for it). Carries dispatched qty plus the frozen Sales
/// Order line prices needed to build the CustomerInvoice (FIN-021).
/// </summary>
public class InvoiceGenerationLine
{
    public Guid Id { get; set; }

    public Guid InvoiceGenerationId { get; set; }

    /// <summary>The frozen Sales Order line this dispatched line belongs to.</summary>
    public Guid SalesOrderLineId { get; set; }

    public Guid ProductId { get; set; }

    /// <summary>Dispatched quantity (event qty only, FIN-020b).</summary>
    public decimal Qty { get; set; }

    /// <summary>Frozen unit price from the Sales Order line (FIN-021).</summary>
    public decimal UnitPrice { get; set; }

    /// <summary>Frozen line discount amount from the Sales Order line (FIN-021).</summary>
    public decimal Discount { get; set; }

    /// <summary>Frozen tax rate percent from the Sales Order line (FIN-021).</summary>
    public decimal TaxRate { get; set; }

    /// <summary>Frozen Sales Order line quantity (INC3: discount proration + final-invoice remainder, D8).</summary>
    public decimal SalesOrderQty { get; set; }

    /// <summary>Frozen Sales Order line net amount (INC3 remainder target, D8).</summary>
    public decimal SalesOrderNetAmount { get; set; }

    /// <summary>Frozen Sales Order line tax amount (INC3 remainder target, D8).</summary>
    public decimal SalesOrderTaxAmount { get; set; }

    /// <summary>Frozen Sales Order line total amount (INC3 remainder target, D8).</summary>
    public decimal SalesOrderTotalAmount { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-039: Reconciliation run record — one row per job sweep. Finance-owned
/// table in the `finance` schema; branch scope via global query filter.
/// </summary>
public class ReconciliationReport
{
    public Guid Id { get; set; }

    public Guid BranchId { get; set; }

    public DateTimeOffset RunAt { get; set; }

    public DateTimeOffset WindowStart { get; set; }

    public DateTimeOffset WindowEnd { get; set; }

    public int TotalChecked { get; set; }

    public int MismatchCount { get; set; }

    public int PendingCount { get; set; }

    public int FailedCount { get; set; }

    public int NotStartedCount { get; set; }

    public int SkippedWithoutReasonCount { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-039: Individual mismatch within a reconciliation report.
/// </summary>
public class ReconciliationMismatch
{
    public Guid Id { get; set; }

    public Guid ReportId { get; set; }

    public Guid DispatchId { get; set; }

    public Guid BranchId { get; set; }

    public string Status { get; set; } = string.Empty;

    public string? SkipReason { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public string Severity { get; set; } = string.Empty;

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
