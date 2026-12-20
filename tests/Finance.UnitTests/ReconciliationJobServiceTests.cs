using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for ReconciliationJobService (B1: FIN-039 reconciliation job).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class ReconciliationJobServiceTests
{
    private static FinanceDbContext NewSystemContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-recon-job-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private sealed class FakeInvoiceReconciliationQuery : IInvoiceReconciliationQuery
    {
        public ReconciliationReportDto Report { get; set; } = new(0, 0, 0, 0, 0, 0, Array.Empty<ReconciliationMismatchDto>());

        public Task<ReconciliationReportDto> ReconcileAsync(
            DateTimeOffset windowStart,
            DateTimeOffset windowEnd,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(Report);
    }

    private static ReconciliationJobService BuildService(FinanceDbContext db, FakeInvoiceReconciliationQuery query) =>
        new(db, query);

    #region FIN-039: Reconciliation job service

    [Fact]
    public async Task FIN_039_Job_RunAsync_CreatesReportRow_WhenNoMismatches()
    {
        await using var db = NewSystemContext();
        var query = new FakeInvoiceReconciliationQuery
        {
            Report = new ReconciliationReportDto(5, 0, 0, 0, 0, 0, Array.Empty<ReconciliationMismatchDto>()),
        };
        var service = BuildService(db, query);

        int mismatches = await service.RunAsync();

        Assert.Equal(0, mismatches);
        var report = await db.ReconciliationReports.SingleAsync();
        Assert.Equal(5, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Equal(0, report.PendingCount);
        Assert.Equal(0, report.FailedCount);
        Assert.Equal(0, report.NotStartedCount);
        Assert.Equal(0, report.SkippedWithoutReasonCount);
        Assert.Equal(Guid.Empty, report.BranchId);
        Assert.Empty(await db.ReconciliationMismatches.ToListAsync());
    }

    [Fact]
    public async Task FIN_039_Job_RunAsync_CreatesReportAndMismatchRows()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var query = new FakeInvoiceReconciliationQuery
        {
            Report = new ReconciliationReportDto(
                3, 2, 1, 1, 0, 0,
                [
                    new ReconciliationMismatchDto(Guid.NewGuid(), branchId, "Pending", null, DateTimeOffset.UtcNow.AddHours(-5), "High"),
                    new ReconciliationMismatchDto(Guid.NewGuid(), branchId, "Failed", null, DateTimeOffset.UtcNow.AddHours(-3), "High"),
                ]),
        };
        var service = BuildService(db, query);

        int mismatchCount = await service.RunAsync();

        Assert.Equal(2, mismatchCount);
        var report = await db.ReconciliationReports.SingleAsync();
        Assert.Equal(3, report.TotalChecked);
        Assert.Equal(2, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(0, report.NotStartedCount);
        Assert.Equal(0, report.SkippedWithoutReasonCount);

        var mismatchRows = await db.ReconciliationMismatches
            .OrderBy(m => m.Status)
            .ToListAsync();
        Assert.Equal(2, mismatchRows.Count);
        Assert.Equal("Failed", mismatchRows[0].Status);
        Assert.Equal("Pending", mismatchRows[1].Status);
        Assert.All(mismatchRows, m => Assert.Equal(report.Id, m.ReportId));
        Assert.All(mismatchRows, m => Assert.Equal(branchId, m.BranchId));
    }

    [Fact]
    public async Task FIN_039_Job_RunAsync_WithSkippedWithoutReasonMismatch()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var query = new FakeInvoiceReconciliationQuery
        {
            Report = new ReconciliationReportDto(
                1, 1, 0, 0, 0, 1,
                [
                    new ReconciliationMismatchDto(Guid.NewGuid(), branchId, "Skipped", null, DateTimeOffset.UtcNow.AddHours(-1), "High"),
                ]),
        };
        var service = BuildService(db, query);

        int mismatchCount = await service.RunAsync();

        Assert.Equal(1, mismatchCount);
        var report = await db.ReconciliationReports.SingleAsync();
        Assert.Equal(1, report.SkippedWithoutReasonCount);
        var mismatch = await db.ReconciliationMismatches.SingleAsync();
        Assert.Equal("Skipped", mismatch.Status);
        Assert.Null(mismatch.SkipReason);
    }

    [Fact]
    public async Task FIN_039_Job_RunAsync_MultipleSweeps_CreateMultipleReports()
    {
        await using var db = NewSystemContext();
        var query = new FakeInvoiceReconciliationQuery
        {
            Report = new ReconciliationReportDto(1, 1, 1, 0, 0, 0,
                [
                    new ReconciliationMismatchDto(Guid.NewGuid(), Guid.NewGuid(), "Pending", null, DateTimeOffset.UtcNow.AddHours(-5), "High"),
                ]),
        };
        var service = BuildService(db, query);

        await service.RunAsync();
        await service.RunAsync();

        Assert.Equal(2, await db.ReconciliationReports.CountAsync());
        Assert.Equal(2, await db.ReconciliationMismatches.CountAsync());
    }

    #endregion
}
