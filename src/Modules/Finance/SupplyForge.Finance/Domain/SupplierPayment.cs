namespace SupplyForge.Finance.Domain;

/// <summary>
/// FIN-010 (P1B): Supplier payment statuses.
/// </summary>
public enum SupplierPaymentStatus
{
    Recorded,
    PartiallyAllocated,
    FullyAllocated,
    Reversed,
}

/// <summary>
/// FIN-010 (P1B): Supplier payment record.
/// Records a payment made to a supplier, with RecordingBranchId per FIN-046/FIN-052.
/// Owned by Finance — no other module reads or writes this table.
/// </summary>
public class SupplierPayment
{
    public Guid Id { get; set; }

    /// <summary>The supplier receiving this payment.</summary>
    public Guid SupplierId { get; set; }

    public DateTimeOffset PaymentDate { get; set; }

    /// <summary>Payment method: Cash, Check, Transfer.</summary>
    public string Method { get; set; } = string.Empty;

    /// <summary>External reference (check number, transaction id, etc.).</summary>
    public string Reference { get; set; } = string.Empty;

    public decimal Amount { get; set; }

    /// <summary>Branch context of the user recording the payment (immutable, FIN-046/FIN-052).</summary>
    public Guid RecordingBranchId { get; set; }

    public SupplierPaymentStatus Status { get; set; } = SupplierPaymentStatus.Recorded;

    /// <summary>Idempotency key to prevent duplicate payment recording (IDEM-01..05).</summary>
    public string IdempotencyKey { get; set; } = string.Empty;

    /// <summary>Amount not yet allocated to invoices (supplier credit on the payment, FIN-048).</summary>
    public decimal UnallocatedAmount { get; set; }

    public DateTimeOffset? ReversedAt { get; set; }

    public string? ReversedBy { get; set; }

    public string? ReversalReason { get; set; }

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();

    public ICollection<SupplierPaymentAllocation> Allocations { get; set; } = new List<SupplierPaymentAllocation>();
}

/// <summary>
/// FIN-011 (P1B): Allocation of a supplier payment to one or more supplier invoices.
/// Partial payments supported; unallocated remainder stays on the payment (FIN-048).
/// </summary>
public class SupplierPaymentAllocation
{
    public Guid Id { get; set; }

    public Guid PaymentId { get; set; }

    /// <summary>The invoice being paid.</summary>
    public Guid SupplierInvoiceId { get; set; }

    public decimal Amount { get; set; }

    public DateTimeOffset AllocatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// FIN-014 (P1B): Payment reversal record.
/// Payments are never deleted; a reversal entry with reason is created instead.
/// </summary>
public class SupplierPaymentReversal
{
    public Guid Id { get; set; }

    public Guid OriginalPaymentId { get; set; }

    public string ReversalReason { get; set; } = string.Empty;

    public DateTimeOffset ReversedAt { get; set; }

    public string ReversedBy { get; set; } = string.Empty;

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}
