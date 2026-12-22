using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Reporting.Domain;
using SupplyForge.Reporting.Infrastructure.Data;
using SupplyForge.Reporting.Infrastructure.Services;
using Xunit;

namespace SupplyForge.Reporting.IntegrationTests;

/// <summary>
/// RPT-002 branch-scope enforcement for <see cref="ExecutiveDashboardService"/>:
/// <c>GetDashboardAsync(null)</c> never returns all branches for a
/// branch-scoped caller; a foreign branch read returns an empty dashboard.
/// Tests run against a throwaway SQL Server database with the real reporting
/// migrations applied.
/// </summary>
public sealed class Rpt002BranchScopeTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ReportingDbContext _db = null!;
    private ExecutiveDashboardService _svc = null!;

    private readonly Guid _branchA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private readonly Guid _branchB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    public async Task InitializeAsync()
    {
        _dbName = ThrowawayDatabase.NewName("Rpt002");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using var ctx = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));
        await ctx.Database.MigrateAsync();

        _db = new ReportingDbContext(ThrowawayDatabase.Reporting(_dbName));

        _db.StockLevels.AddRange(
            new StockLevel
            {
                ProductId = Guid.NewGuid(),
                WarehouseId = Guid.NewGuid(),
                LocationId = Guid.NewGuid(),
                BranchId = _branchA,
                OnHand = 10,
                Reserved = 0,
                AvgCost = 10,
                StockValue = 100,
                StockBalanceVersion = 1,
                ProductCostVersion = 1,
            },
            new StockLevel
            {
                ProductId = Guid.NewGuid(),
                WarehouseId = Guid.NewGuid(),
                LocationId = Guid.NewGuid(),
                BranchId = _branchB,
                OnHand = 20,
                Reserved = 0,
                AvgCost = 10,
                StockValue = 200,
                StockBalanceVersion = 1,
                ProductCostVersion = 1,
            });
        _db.InvoiceGenerationSummaries.AddRange(
            new InvoiceGenerationSummary
            {
                DispatchId = Guid.NewGuid(),
                Status = "Failed",
                FailureCount = 3,
                LastAttemptNumber = 1,
                BranchId = _branchA,
                CustomerId = Guid.NewGuid(),
            },
            new InvoiceGenerationSummary
            {
                DispatchId = Guid.NewGuid(),
                Status = "Failed",
                FailureCount = 5,
                LastAttemptNumber = 1,
                BranchId = _branchB,
                CustomerId = Guid.NewGuid(),
            });
        await _db.SaveChangesAsync();

        _svc = new ExecutiveDashboardService(_db, new ScopedBranchScope(_branchA), new ScopedBranchGuard(_branchA));
    }

    public async Task DisposeAsync()
    {
        _db.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task RPT_002_OwnBranch_ReturnsVisible()
    {
        var result = await _svc.GetDashboardAsync(_branchA);
        Assert.Equal(_branchA, result.BranchId);
        Assert.Equal(100m, result.StockValue);
        Assert.Equal(3, result.FailureCount);
    }

    [Fact]
    public async Task RPT_002_ForeignBranch_ReturnsEmpty()
    {
        var result = await _svc.GetDashboardAsync(_branchB);
        Assert.Equal(Guid.Empty, result.BranchId);
        Assert.Equal(0m, result.StockValue);
        Assert.Equal(0, result.FailureCount);
    }

    [Fact]
    public async Task RPT_002_NullBranchId_ForbiddenForScopedUser()
    {
        // A scoped user must not get all-branches aggregation (300 / 8).
        var result = await _svc.GetDashboardAsync(null);
        Assert.Equal(Guid.Empty, result.BranchId);
        Assert.Equal(0m, result.StockValue);
        Assert.Equal(0, result.FailureCount);
    }

    [Fact]
    public async Task RPT_002_NullBranchId_CompanyWide_AllBranches()
    {
        var companyWide = new ExecutiveDashboardService(
            _db, new CompanyWideBranchScope(), new CompanyWideBranchGuard());
        var result = await companyWide.GetDashboardAsync(null);
        Assert.Equal(Guid.Empty, result.BranchId);
        Assert.Equal(300m, result.StockValue);
        Assert.Equal(8, result.FailureCount);
    }

    // ---- test doubles ----

    private sealed class ScopedBranchScope : ICurrentBranchScope
    {
        private readonly Guid _only;
        public ScopedBranchScope(Guid only) => _only = only;
        public IReadOnlyList<Guid> BranchIds => new[] { _only };
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide => false;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid branchId) => branchId == _only;
    }

    private sealed class ScopedBranchGuard : IBranchGuard
    {
        private readonly Guid _only;
        public ScopedBranchGuard(Guid only) => _only = only;
        public void RequireAccess(Guid branchId)
        {
            if (branchId != _only) throw new BranchNotFoundException("foreign branch");
        }
        public bool TryRequireAccess(Guid branchId) => branchId == _only;
        public bool CanAccessAllBranches => false;
    }

    private sealed class CompanyWideBranchScope : ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds => [];
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => [];
        public bool IsCompanyWide => true;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid _) => true;
    }

    private sealed class CompanyWideBranchGuard : IBranchGuard
    {
        public void RequireAccess(Guid _) { }
        public bool TryRequireAccess(Guid _) => true;
        public bool CanAccessAllBranches => true;
    }
}
