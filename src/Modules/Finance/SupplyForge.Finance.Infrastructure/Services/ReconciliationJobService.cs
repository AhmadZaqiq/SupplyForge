using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Infrastructure.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-039 (P1B): Reconciliation job service. Sweeps Finance's own
/// <see cref="FinanceDbContext.InvoiceGenerations"/> table, identifies
/// generations not in a valid end state (Pending / Failed / NotStarted /
/// Skipped-without-reason), writes a <see cref="ReconciliationReport"/> plus
/// <see cref="ReconciliationMismatch"/> rows to the `finance` schema.
/// Called by the Host-hosted <see cref="Host.Integrations.ReconciliationWorker"/>
/// background loop. Branch scope is enforced by FinanceDbContext global query
/// filter and write-scope enforcement (BRN-010). No C/R dependency on other
/// modules (MOD-5).
/// </summary>
public sealed class ReconciliationJobService
{
    private const int DefaultBatchSize = 100;

    private readonly FinanceDbContext _db;
    private readonly IInvoiceReconciliationQuery _query;

    public ReconciliationJobService(FinanceDbContext db, IInvoiceReconciliationQuery query)
    {
        _db = db;
        _query = query;
    }

    /// <summary>
    /// Runs one reconciliation sweep over the last 24 hours. Writes a
    /// <see cref="ReconciliationReport"/> plus <see cref="ReconciliationMismatch"/>
    /// rows to the <c>finance</c> schema. Returns the mismatch count.
    /// </summary>
    public async Task<int> RunAsync(CancellationToken cancellationToken = default)
    {
        var windowEnd = DateTimeOffset.UtcNow;
        var windowStart = windowEnd.AddHours(-24);

        var reportDto = await _query.ReconcileAsync(windowStart, windowEnd, cancellationToken);

        var report = new ReconciliationReport
        {
            Id = Guid.NewGuid(),
            BranchId = Guid.Empty, // system/company-wide scope
            RunAt = windowEnd,
            WindowStart = windowStart,
            WindowEnd = windowEnd,
            TotalChecked = reportDto.TotalChecked,
            MismatchCount = reportDto.MismatchCount,
            PendingCount = reportDto.PendingCount,
            FailedCount = reportDto.FailedCount,
            NotStartedCount = reportDto.NotStartedCount,
            SkippedWithoutReasonCount = reportDto.SkippedWithoutReasonCount,
            CreatedAt = windowEnd,
        };
        _db.ReconciliationReports.Add(report);

        foreach (var m in reportDto.Mismatches)
        {
            _db.ReconciliationMismatches.Add(new ReconciliationMismatch
            {
                Id = Guid.NewGuid(),
                ReportId = report.Id,
                DispatchId = m.DispatchId,
                BranchId = m.BranchId,
                Status = m.Status,
                SkipReason = m.SkipReason,
                UpdatedAt = m.UpdatedAt,
                Severity = m.Severity,
            });
        }

        await _db.SaveChangesAsync(cancellationToken);
        return reportDto.MismatchCount;
    }
}
