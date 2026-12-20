using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for InvoiceReconciliationQueryService (B1: FIN-039).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class InvoiceReconciliationQueryTests
{
    private static FinanceDbContext NewSystemContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-recon-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static InvoiceReconciliationQueryService BuildService(FinanceDbContext db) =>
        new(db);

    private static InvoiceGeneration MakeGeneration(
        Guid id,
        Guid dispatchId,
        Guid branchId,
        InvoiceGenerationStatus status,
        DateTimeOffset updatedAt,
        string? skipReason = null,
        string? skipComment = null)
    {
        return new InvoiceGeneration
        {
            Id = id,
            DispatchId = dispatchId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = status,
            SkipReason = skipReason,
            SkipComment = skipComment,
            CreatedAt = updatedAt.AddDays(-1),
            UpdatedAt = updatedAt,
            RowVersion = new byte[8],
        };
    }

    #region FIN-039: Reconciliation query

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ReturnsPendingAsMismatch()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var pending = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(pending);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Pending", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(pending.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ReturnsFailedAsMismatch()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var failed = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Failed, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(failed);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Failed", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ReturnsNotStartedAsMismatch()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var notStarted = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.NotStarted, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(notStarted);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.NotStartedCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("NotStarted", report.Mismatches[0].Status);
        Assert.Equal("Medium", report.Mismatches[0].Severity);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ReturnsSkippedWithoutReasonAsMismatch()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var skippedNoReason = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Skipped, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(skippedNoReason);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.SkippedWithoutReasonCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Skipped", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
    }

    [Fact]
    public async Task FIN_039_Reconcile_ExcludesSucceededWithCustomerInvoice()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var succeeded = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Succeeded, DateTimeOffset.UtcNow.AddHours(-5));
        succeeded.CustomerInvoiceId = Guid.NewGuid();
        db.InvoiceGenerations.Add(succeeded);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_039_Reconcile_FlagsSucceededWithoutCustomerInvoice()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var falseSucceeded = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Succeeded, DateTimeOffset.UtcNow.AddHours(-5));
        // CustomerInvoiceId deliberately null — false success.
        db.InvoiceGenerations.Add(falseSucceeded);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Succeeded", report.Mismatches[0].Status);
        Assert.Equal("missing_customer_invoice", report.Mismatches[0].SkipReason);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(falseSucceeded.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_039_Reconcile_FlagsAwaitingInvoiceWithoutSnapshot()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var awaiting = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.AwaitingInvoice, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(awaiting);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("AwaitingInvoice", report.Mismatches[0].Status);
        Assert.Equal("missing_dispatch_snapshot", report.Mismatches[0].SkipReason);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(awaiting.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_039_Reconcile_AwaitingInvoiceWithSnapshot_NotFlagged()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var awaiting = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.AwaitingInvoice, DateTimeOffset.UtcNow.AddHours(-5));
        db.InvoiceGenerations.Add(awaiting);
        db.InvoiceGenerationLines.Add(new InvoiceGenerationLine
        {
            Id = Guid.NewGuid(),
            InvoiceGenerationId = awaiting.Id,
            SalesOrderLineId = Guid.NewGuid(),
            ProductId = Guid.NewGuid(),
            Qty = 1m,
            UnitPrice = 10m,
            Discount = 0m,
            TaxRate = 0m,
        });
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ExcludesSkippedWithReasonAndComment()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var skipped = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Skipped, DateTimeOffset.UtcNow.AddHours(-5),
            skipReason: "non_billable", skipComment: "Tax-exempt customer");
        db.InvoiceGenerations.Add(skipped);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_EmptyWhenNoMatches()
    {
        await using var db = NewSystemContext();
        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(0, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_ExcludesOutsideWindow()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var oldPending = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddDays(-2));
        db.InvoiceGenerations.Add(oldPending);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(-1));

        Assert.Equal(0, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_BranchScope_FiltersByAccessibleBranch()
    {
        var accessibleBranch = Guid.NewGuid();
        var inaccessibleBranch = Guid.NewGuid();
        string dbName = $"finance-recon-{Guid.NewGuid():N}";

        // Create data with system scope
        await using var writeDb = new FinanceDbContext(
            new DbContextOptionsBuilder<FinanceDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options, SystemBranchScope.Create());
        var accessibleGen = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), accessibleBranch,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-5));
        var foreignGen = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), inaccessibleBranch,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-5));
        writeDb.InvoiceGenerations.AddRange(accessibleGen, foreignGen);
        await writeDb.SaveChangesAsync();

        // Query with branch scope
        await using var queryDb = new FinanceDbContext(
            new DbContextOptionsBuilder<FinanceDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options, new RequestBranchScope(new[] { accessibleBranch }, false));
        var service = BuildService(queryDb);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(accessibleBranch, report.Mismatches[0].BranchId);
    }

    [Fact]
    public async Task FIN_037_FIN_039_Reconcile_MultipleMismatches_AllReported()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        db.InvoiceGenerations.AddRange(
            MakeGeneration(Guid.NewGuid(), Guid.NewGuid(), branchId,
                InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-5)),
            MakeGeneration(Guid.NewGuid(), Guid.NewGuid(), branchId,
                InvoiceGenerationStatus.Failed, DateTimeOffset.UtcNow.AddHours(-3)),
            MakeGeneration(Guid.NewGuid(), Guid.NewGuid(), branchId,
                InvoiceGenerationStatus.NotStarted, DateTimeOffset.UtcNow.AddHours(-1)));
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(3, report.TotalChecked);
        Assert.Equal(3, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Equal(1, report.NotStartedCount);
        Assert.Equal(3, report.Mismatches.Count);
    }

    #endregion
}
