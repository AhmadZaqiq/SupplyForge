using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Reporting.Contracts;
using SupplyForge.Reporting.Infrastructure.Data;

namespace SupplyForge.Reporting.Infrastructure.Services;

/// <summary>
/// Thin executive dashboard (RPT-010 subset: stock value + failure count only).
/// StockValue = Σ StockLevel.StockValue per branch.
/// FailureCount = Σ InvoiceGenerationSummary.FailureCount per branch.
/// </summary>
/// <remarks>
/// RPT-002: branch-scope enforcement — <c>GetDashboardAsync(null)</c> never
/// returns all branches for a branch-scoped caller (no null=all). A foreign
/// branch read returns an empty dashboard rather than leaking data.
/// </remarks>
public sealed class ExecutiveDashboardService
{
    private readonly ReportingDbContext _db;
    private readonly ICurrentBranchScope _branchScope;
    private readonly IBranchGuard _branchGuard;

    public ExecutiveDashboardService(
        ReportingDbContext db,
        ICurrentBranchScope branchScope,
        IBranchGuard branchGuard)
    {
        _db = db;
        _branchScope = branchScope;
        _branchGuard = branchGuard;
    }

    /// <summary>
    /// Returns the dashboard row for a single branch.
    /// </summary>
    public async Task<ExecutiveDashboardDto> GetDashboardAsync(Guid? branchId, CancellationToken ct = default)
    {
        // RPT-002: a specific branch is only readable when the caller can access it.
        if (branchId is Guid bid)
        {
            if (!_branchGuard.TryRequireAccess(bid))
            {
                // Foreign branch: empty dashboard, never leak or throw for a read.
                return new ExecutiveDashboardDto(Guid.Empty, 0m, 0);
            }
        }
        else
        {
            // Null branchId: company-wide/system callers may read all branches;
            // branch-scoped callers must not get all-branches aggregation → forbidden (empty).
            if (!_branchScope.CanAccess(Guid.Empty))
            {
                return new ExecutiveDashboardDto(Guid.Empty, 0m, 0);
            }
        }

        var stockQuery = _db.StockLevels.AsQueryable();
        var failureQuery = _db.InvoiceGenerationSummaries.AsQueryable();

        if (branchId is Guid filtered)
        {
            stockQuery = stockQuery.Where(x => x.BranchId == filtered);
            failureQuery = failureQuery.Where(x => x.BranchId == filtered);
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
