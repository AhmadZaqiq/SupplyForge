namespace SupplyForge.Finance.Domain;

/// <summary>
/// INB-042 (P1A): Finance's record that a supplier return has been notified and
/// that a supplier credit/debit note is expected.
/// <para>
/// This is a <b>notification / expectation</b> record, not a financial document.
/// The PRD (INB-042) requires Finance to be <i>notified to expect</i> a
/// credit/debit note when a supplier return ships; it does <b>not</b> specify
/// that Finance auto-creates a <see cref="CreditNote"/> (which would require an
/// amount, note number and invoice linkage the <c>SupplierReturnPosted</c> event
/// does not carry). Creating the actual credit/debit note remains a manual
/// Finance action under FIN-007. See
/// <c>docs/OWNER-DECISIONS-REVIEW.md</c> for the owner brief on that ambiguity.
/// </para>
/// <para>
/// Exactly one expectation row exists per supplier return (unique
/// <see cref="SupplierReturnId"/>), so duplicate event delivery is a no-op
/// (idempotent, IDEM-03). Owned by Finance — no other module reads or writes
/// this table (MOD-1). Branch-owned via <see cref="BranchId"/> (BRN-010).
/// </para>
/// </summary>
public class SupplierReturnExpectation
{
    public Guid Id { get; set; }

    /// <summary>The supplier return this expectation refers to (unique).</summary>
    public Guid SupplierReturnId { get; set; }

    /// <summary>The supplier the return was sent to (identifier only, DM-4).</summary>
    public Guid SupplierId { get; set; }

    /// <summary>Owning branch — from the supplier return (BRN-010).</summary>
    public Guid BranchId { get; set; }

    /// <summary>Warehouse the returned stock left (identifier only, DM-4).</summary>
    public Guid WarehouseId { get; set; }

    /// <summary>When the supplier return shipped (from the event payload).</summary>
    public DateTimeOffset ShippedAt { get; set; }

    /// <summary>Correlation id of the originating <c>SupplierReturnPosted</c> event.</summary>
    public string? CorrelationId { get; set; }

    /// <summary>Status: Expected (default) → Noted (a credit/debit note was later recorded).</summary>
    public string Status { get; set; } = SupplierReturnExpectationStatus.Expected;

    public DateTimeOffset CreatedAt { get; set; }

    public DateTimeOffset UpdatedAt { get; set; }

    public byte[] RowVersion { get; set; } = Array.Empty<byte>();
}

/// <summary>
/// INB-042: supplier-return expectation status string codes (DM-5).
/// </summary>
public static class SupplierReturnExpectationStatus
{
    public const string Expected = "Expected";
    public const string Noted = "Noted";

    public static bool IsValid(string status) => status is Expected or Noted;
}