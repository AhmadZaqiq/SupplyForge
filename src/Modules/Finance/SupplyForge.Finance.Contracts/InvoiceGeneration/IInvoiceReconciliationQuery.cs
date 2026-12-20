namespace SupplyForge.Finance.Contracts.InvoiceGeneration;

/// <summary>
/// FIN-039 (P1B): Reconciliation query contract — identifies dispatches whose
/// invoice generation is not in a valid end state. Finance-owned query over
/// its own InvoiceGeneration table; branch scope applied via DbContext global
/// filter (BRN-010). No C/R dependency on other modules (MOD-5).
/// </summary>
public interface IInvoiceReconciliationQuery
{
    /// <summary>
    /// Reconciles invoice generations within <paramref name="windowStart"/> to
    /// <paramref name="windowEnd"/>. Returns mismatches: generations that are
    /// Pending (stuck), Failed (open incident), NotStarted (unprocessed), or
    /// Skipped without reason/comment (invalid per FIN-029a).
    /// </summary>
    Task<ReconciliationReportDto> ReconcileAsync(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Reconciliation report summarizing invoice generation mismatches.
/// </summary>
public sealed record ReconciliationReportDto(
    int TotalChecked,
    int MismatchCount,
    int PendingCount,
    int FailedCount,
    int NotStartedCount,
    int SkippedWithoutReasonCount,
    IReadOnlyList<ReconciliationMismatchDto> Mismatches);

/// <summary>
/// Individual reconciliation mismatch entry.
/// </summary>
public sealed record ReconciliationMismatchDto(
    Guid DispatchId,
    Guid BranchId,
    string Status,
    string? SkipReason,
    DateTimeOffset UpdatedAt,
    string Severity);
