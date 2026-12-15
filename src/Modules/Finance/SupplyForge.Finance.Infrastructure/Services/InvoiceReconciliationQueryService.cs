using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-039 (P1B): Reconciliation query over Finance's own InvoiceGeneration table.
/// Identifies generations not in a valid end state (Succeeded or Skipped-with-reason).
/// Branch scope applied via DbContext global query filter (BRN-010). No C/R
/// dependency on other modules (MOD-5).
/// </summary>
public sealed class InvoiceReconciliationQueryService : IInvoiceReconciliationQuery
{
    private readonly FinanceDbContext _db;

    public InvoiceReconciliationQueryService(FinanceDbContext db)
    {
        _db = db;
    }

    public async Task<ReconciliationReportDto> ReconcileAsync(
        DateTimeOffset windowStart,
        DateTimeOffset windowEnd,
        CancellationToken cancellationToken = default)
    {
        var generations = await _db.InvoiceGenerations
            .Where(g => g.UpdatedAt >= windowStart && g.UpdatedAt <= windowEnd)
            .OrderBy(g => g.UpdatedAt)
            .ToListAsync(cancellationToken);

        // FIN-020 INC3: an AwaitingInvoice row WITH a dispatch snapshot is
        // processable backlog, not a mismatch; only snapshot-less legacy
        // rows (D11) are flagged.
        var awaitingIds = generations
            .Where(g => g.Status == InvoiceGenerationStatus.AwaitingInvoice)
            .Select(g => g.Id)
            .ToList();
        var awaitingWithSnapshot = awaitingIds.Count == 0
            ? new HashSet<Guid>()
            : new HashSet<Guid>(await _db.InvoiceGenerationLines
                .IgnoreQueryFilters()
                .Where(l => awaitingIds.Contains(l.InvoiceGenerationId))
                .Select(l => l.InvoiceGenerationId)
                .Distinct()
                .ToListAsync(cancellationToken));

        var mismatches = new List<ReconciliationMismatchDto>();
        int pendingCount = 0;
        int failedCount = 0;
        int notStartedCount = 0;
        int skippedWithoutReasonCount = 0;

        foreach (var g in generations)
        {
            switch (g.Status)
            {
                case InvoiceGenerationStatus.Pending:
                    pendingCount++;
                    mismatches.Add(new ReconciliationMismatchDto(
                        g.DispatchId, g.BranchId, "Pending", null, g.UpdatedAt, "High"));
                    break;
                case InvoiceGenerationStatus.Failed:
                    failedCount++;
                    mismatches.Add(new ReconciliationMismatchDto(
                        g.DispatchId, g.BranchId, "Failed", null, g.UpdatedAt, "High"));
                    break;
                case InvoiceGenerationStatus.NotStarted:
                    notStartedCount++;
                    mismatches.Add(new ReconciliationMismatchDto(
                        g.DispatchId, g.BranchId, "NotStarted", null, g.UpdatedAt, "Medium"));
                    break;
                case InvoiceGenerationStatus.Skipped:
                    if (string.IsNullOrWhiteSpace(g.SkipReason) || string.IsNullOrWhiteSpace(g.SkipComment))
                    {
                        skippedWithoutReasonCount++;
                        mismatches.Add(new ReconciliationMismatchDto(
                            g.DispatchId, g.BranchId, "Skipped", g.SkipReason, g.UpdatedAt, "High"));
                    }
                    break;
                case InvoiceGenerationStatus.Succeeded:
                    if (g.CustomerInvoiceId is null)
                    {
                        // False success: generation marked Succeeded but no
                        // CustomerInvoice was linked (FIN-020 not yet available).
                        mismatches.Add(new ReconciliationMismatchDto(
                            g.DispatchId, g.BranchId, "Succeeded", "missing_customer_invoice", g.UpdatedAt, "High"));
                    }
                    // Valid end state (CustomerInvoiceId != null) — not a mismatch
                    break;
                case InvoiceGenerationStatus.AwaitingInvoice:
                    if (!awaitingWithSnapshot.Contains(g.Id))
                    {
                        mismatches.Add(new ReconciliationMismatchDto(
                            g.DispatchId, g.BranchId, "AwaitingInvoice", "missing_dispatch_snapshot", g.UpdatedAt, "High"));
                    }
                    break;
            }
        }

        return new ReconciliationReportDto(
            generations.Count,
            mismatches.Count,
            pendingCount,
            failedCount,
            notStartedCount,
            skippedWithoutReasonCount,
            mismatches);
    }
}
