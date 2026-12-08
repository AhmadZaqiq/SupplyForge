using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;

namespace SupplyForge.Finance.Infrastructure.Services;

/// <summary>
/// FIN-037 (P1B): Monitoring query over Finance's own InvoiceGeneration table.
/// Lists dispatches whose invoice generation is Pending/Failed older than a
/// threshold, any Skipped generation (carries a skip reason per FIN-029a), or
/// any AwaitingInvoice generation (processed but waiting for FIN-020 to link a
/// CustomerInvoice). Branch scope applied via the DbContext global query filter
/// (BRN-010). No C/R dependency on other modules (MOD-5).
/// </summary>
public sealed class InvoiceGenerationQueryService : IInvoiceGenerationQuery
{
    private readonly FinanceDbContext _db;

    public InvoiceGenerationQueryService(FinanceDbContext db)
    {
        _db = db;
    }

    public async Task<IReadOnlyList<InvoiceGenerationSummaryDto>> GetMonitoringQueueAsync(
        DateTimeOffset olderThan,
        CancellationToken cancellationToken = default)
    {
        return await _db.InvoiceGenerations
            .Where(g =>
                ((g.Status == InvoiceGenerationStatus.Pending ||
                  g.Status == InvoiceGenerationStatus.Failed) && g.UpdatedAt < olderThan)
                || g.Status == InvoiceGenerationStatus.Skipped
                || g.Status == InvoiceGenerationStatus.AwaitingInvoice)
            .OrderBy(g => g.UpdatedAt)
            .Select(g => new InvoiceGenerationSummaryDto(
                g.Id,
                g.DispatchId,
                g.SalesOrderId,
                g.BranchId,
                g.CustomerId,
                g.Status.ToString(),
                g.SkipReason,
                g.SkipComment,
                g.CustomerInvoiceId,
                g.CreatedAt,
                g.UpdatedAt))
            .ToListAsync(cancellationToken);
    }
}
