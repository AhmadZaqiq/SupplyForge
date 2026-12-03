namespace SupplyForge.Finance.Contracts.InvoiceGeneration;

/// <summary>
/// FIN-037 (P1B): Monitoring query contract — lists dispatches whose invoice
/// generation is Pending/Failed/Skipped older than a threshold, or that carry
/// a skip reason. Finance-owned query over its own InvoiceGeneration table;
/// branch scope applied via the DbContext global filter (BRN-010).
/// </summary>
public interface IInvoiceGenerationQuery
{
    /// <summary>
    /// Returns invoice generations that need monitoring attention:
    /// Pending or Failed generations older than <paramref name="olderThan"/>,
    /// or any Skipped generation (carries a skip reason per FIN-029a).
    /// </summary>
    Task<IReadOnlyList<InvoiceGenerationSummaryDto>> GetMonitoringQueueAsync(
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Summary view of an InvoiceGeneration row for monitoring/reconciliation.
/// Uses primitives only — Finance.Contracts is a leaf assembly (MOD-1).
/// </summary>
public sealed record InvoiceGenerationSummaryDto(
    Guid Id,
    Guid DispatchId,
    Guid SalesOrderId,
    Guid BranchId,
    Guid CustomerId,
    string Status,
    string? SkipReason,
    string? SkipComment,
    Guid? CustomerInvoiceId,
    DateTimeOffset CreatedAt,
    DateTimeOffset UpdatedAt);
