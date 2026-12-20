namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-030 (P1B): Customer payment statuses (AR). A recorded payment holds an
/// unallocated remainder that is the customer's credit on the payment until
/// customer invoices (FIN-020) exist to allocate against.
/// </summary>
public enum CustomerPaymentStatus
{
    Recorded,
    Reversed,
}

/// <summary>
/// FIN-030 (P1B): Customer payment record (AR). Records a payment received from
/// a customer, with RecordingBranchId per FIN-046/FIN-052. Overpayment is kept as
/// customer credit on the payment (UnallocatedAmount). Owned by Finance — no other
/// module reads or writes this table.
/// </summary>
public class CustomerPayment
{
    public Guid Id { get; set; }

    /// <summary>The customer making this payment.</summary>
    public Guid CustomerId { get; set; }

    public DateTimeOffset PaymentDate { get; set; }

    /// <summary>Payment method: Cash, Check, Transfer.</summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>External reference (check number, transaction id, etc.).</summary>
    public string Reference { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    /// <summary>Branch context of the user recording the payment (immutable, FIN-046/FIN-052).</summary>
    public Guid RecordingBranchId { get; set; }

    public CustomerPaymentStatus Status { get; set; } = CustomerPaymentStatus.Recorded;

    /// <summary>Idempotency key to prevent duplicate payment recording (IDEM-01..05).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>
    /// Amount not yet allocated to customer invoices — the customer's credit on the
    /// payment (FIN-030 overpayment). Reduced as customer invoices (FIN-020) are allocated.
    /// </summary>
    public decimal UnallocatedAmount { get; set; }

    public DateTimeOffset? ReversedAt { get; set; }

    public string? ReversedBy { get; set; }

    public string? ReversalReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<CustomerPaymentAllocation> Allocations { get; set; } = new List<CustomerPaymentAllocation>();
}

/// <summary>
/// FIN-030 (P1B): Allocation of a customer payment to a customer invoice.
/// Partial allocation supported; the unallocated remainder stays on the
/// payment (FIN-030). Branch snapshot fields record recording vs invoice
/// owning branch for FIN-047 audit (allocation behavior is FIN-020 INC4).
/// </summary>
public class CustomerPaymentAllocation
{
    public Guid Id { get; set; }

    public Guid PaymentId { get; set; }

    /// <summary>The customer invoice being paid (FIN-020).</summary>
    public Guid CustomerInvoiceId { get; set; }

    /// <summary>Branch of the user recording the allocation (snapshot, FIN-047).</summary>
    public Guid RecordingBranchId { get; set; }

    /// <summary>Owning branch of the allocated invoice (snapshot, FIN-047).</summary>
    public Guid InvoiceBranchId { get; set; }

    public decimal Amount { get; set; }

    public DateTimeOffset AllocatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-030 (AR reversal; PRD FIN-014 is AP-side — same rule mirrored):
/// customer payment reversal record. Payments are never
/// deleted; a reversal entry with reason is created instead.
/// </summary>
public class CustomerPaymentReversal
{
    public Guid Id { get; set; }

    public Guid OriginalPaymentId { get; set; }

    public string ReversalReason { get; set; } = string.Empty;

    public DateTimeOffset ReversedAt { get; set; }

    public string ReversedBy { get; set; } = string.Empty;

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}