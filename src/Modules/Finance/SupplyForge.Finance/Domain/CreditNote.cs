namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-007: Credit note vs debit note type.
/// Credit note reduces payable; debit note increases payable.
/// </summary>
public enum CreditNoteType
{
    Credit,
    Debit,
}

/// <summary>
/// FIN-007: Credit/debit note status lifecycle.
/// </summary>
public enum CreditNoteStatus
{
    Draft,
    Issued,
    Applied,
    Voided,
}

/// <summary>
/// FIN-007 (P1B): Supplier credit/debit note record.
/// Linked to a SupplierInvoice; reduces (credit) or increases (debit) the
/// payable amount on that invoice. Owned by Finance — no other module
/// reads or writes this table.
/// </summary>
public class CreditNote
{
    public Guid Id { get; set; }

    /// <summary>The supplier issuing this credit/debit note.</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Credit note or debit note number. Unique per supplier.</summary>
    public string NoteNumber { get; set; } = string.Empty;

    public DateTimeOffset NoteDate { get; set; }

    /// <summary>Credit reduces payable; Debit increases payable.</summary>
    public CreditNoteType Type { get; set; }

    /// <summary>Note amount (positive magnitude).</summary>
    public decimal Amount { get; set; }

    /// <summary>Reason for the credit/debit note.</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>Link to the source supplier invoice this note applies to.</summary>
    public Guid? SupplierInvoiceId { get; set; }

    /// <summary>Owning branch — from the linked supplier invoice.</summary>
    public Guid BranchId { get; set; }

    public CreditNoteStatus Status { get; set; } = CreditNoteStatus.Draft;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<CreditNoteLine> Lines { get; set; } = new List<CreditNoteLine>();
}

/// <summary>
/// FIN-007: Credit/debit note line — carries price, discount, tax from the
/// linked invoice lines (frozen at note time).
/// </summary>
public class CreditNoteLine
{
    public Guid Id { get; set; }

    public Guid CreditNoteId { get; set; }

    public Guid ProductId { get; set; }

    public decimal Qty { get; set; }

    public decimal UnitPrice { get; set; }

    public decimal Discount { get; set; }

    public decimal Tax { get; set; }

    public decimal LineTotal { get; set; }

    /// <summary>Link to the specific supplier invoice line this credit applies to.</summary>
    public Guid? SupplierInvoiceLineId { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
