using Microsoft.EntityFrameworkCore;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Services;

/// <summary>
/// Thin executive dashboard (RPT-010 subset: stock value + failure count only).
/// StockValue = Σ StockLevel.StockValue per branch.
/// FailureCount = Σ InvoiceGenerationSummary.FailureCount per branch.
/// </summary>
public sealed class ExecutiveDashboardService
{
    private readonly ReportingDbContext _db;

    public ExecutiveDashboardService(ReportingDbContext db)
    {
        _db = db;
    }

    /// <summary>
    /// Returns the dashboard row for a single branch. Empty branch → all branches.
    /// </summary>
    public async Task<ExecutiveDashboardDto> GetDashboardAsync(Guid? branchId, CancellationToken ct = default)
    {
        var stockQuery = _db.StockLevels.AsQueryable();
        var failureQuery = _db.InvoiceGenerationSummaries.AsQueryable();

        if (branchId is Guid bid)
        {
            stockQuery = stockQuery.Where(x => x.BranchId == bid);
            failureQuery = failureQuery.Where(x => x.BranchId == bid);
        }

        decimal stockValue = await stockQuery
            .SumAsync(x => x.StockValue, ct);
        int failureCount = await failureQuery
            .SumAsync(x => (int?)x.FailureCount ?? 0, ct);

        return new ExecutiveDashboardDto(
            branchId ?? Guid.Empty,
            stockValue,
            failureCount);
    }
}
