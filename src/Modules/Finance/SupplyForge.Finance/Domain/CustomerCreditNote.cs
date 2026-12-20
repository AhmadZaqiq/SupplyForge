namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-025 (P1B): AR credit note status lifecycle (mirrors the AP
/// <see cref="CreditNoteStatus"/> shape from FIN-007).
/// </summary>
public enum CustomerCreditNoteStatus
{
    Draft,
    Issued,
    Applied,
    Voided,
}

/// <summary>
/// FIN-025 (P1B): Customer credit note (AR). Refers to a
/// <see cref="CustomerInvoice"/>, has a reason, and reduces the receivable
/// when applied (partial or full). Cumulative credit notes against an
/// invoice are capped at the original invoice total (FIN-CALC-13, §6.6.5);
/// enforcement lands with the INC2 service. Owned by Finance — no other
/// module reads or writes this table. Owner decisions 2026-12-15
/// (`docs/OWNER-BRIEF-2.md`): applying reduces the open balance and, on an
/// unpaid balance, credit exposure; on a fully paid invoice the amount
/// becomes customer credit (status stays Paid); a note exceeding the open
/// balance is rejected whole by the service (INC2).
/// </summary>
public class CustomerCreditNote
{
    public Guid Id { get; set; }

    /// <summary>The customer the note is issued to (from the linked invoice).</summary>
    public Guid CustomerId { get; set; }

    /// <summary>Credit note number. Unique per customer (FIN-002-style).</summary>
    public string NoteNumber { get; set; } = string.Empty;

    public DateTimeOffset NoteDate { get; set; }

    /// <summary>Note amount (positive magnitude).</summary>
    public decimal Amount { get; set; }

    /// <summary>Reason for the credit note (required by FIN-025).</summary>
    public string Reason { get; set; } = string.Empty;

    /// <summary>The customer invoice this note refers to (required).</summary>
    public Guid CustomerInvoiceId { get; set; }

    /// <summary>Owning branch — from the linked customer invoice.</summary>
    public Guid BranchId { get; set; }

    public CustomerCreditNoteStatus Status { get; set; } = CustomerCreditNoteStatus.Draft;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
