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
/// Unit tests for InvoiceGenerationQueryService (B1: FIN-037).
/// Uses the EF InMemory provider. Requirement IDs are included in every
/// test name (NFR-051).
/// </summary>
public sealed class InvoiceGenerationQueryTests
{
    private static FinanceDbContext NewSystemContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-query-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static InvoiceGenerationQueryService BuildService(FinanceDbContext db) =>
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

    #region FIN-037: Monitoring queue

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ReturnsPendingOlderThanThreshold()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var oldPending = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-25));
        var recentPending = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1));
        db.InvoiceGenerations.AddRange(oldPending, recentPending);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Pending.ToString(), result[0].Status);
        Assert.Equal(oldPending.DispatchId, result[0].DispatchId);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ReturnsFailedOlderThanThreshold()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var oldFailed = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Failed, DateTimeOffset.UtcNow.AddHours(-25));
        db.InvoiceGenerations.Add(oldFailed);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Failed.ToString(), result[0].Status);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ReturnsSkippedAnyAge()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var recentSkipped = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Skipped, DateTimeOffset.UtcNow.AddMinutes(-5),
            skipReason: "non_billable", skipComment: "Tax-exempt customer");
        db.InvoiceGenerations.Add(recentSkipped);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Skipped.ToString(), result[0].Status);
        Assert.Equal("non_billable", result[0].SkipReason);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ExcludesSucceeded()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var succeeded = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Succeeded, DateTimeOffset.UtcNow.AddHours(-25));
        db.InvoiceGenerations.Add(succeeded);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ExcludesNotStarted()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var notStarted = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.NotStarted, DateTimeOffset.UtcNow.AddHours(-25));
        db.InvoiceGenerations.Add(notStarted);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_ExcludesPendingNewerThanThreshold()
    {
        await using var db = NewSystemContext();
        var branchId = Guid.NewGuid();
        var recentPending = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), branchId,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-1));
        db.InvoiceGenerations.Add(recentPending);
        await db.SaveChangesAsync();

        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_EmptyWhenNoMatches()
    {
        await using var db = NewSystemContext();
        var service = BuildService(db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    [Fact]
    public async Task FIN_037_GetMonitoringQueue_BranchScope_FiltersByAccessibleBranch()
    {
        var accessibleBranch = Guid.NewGuid();
        var inaccessibleBranch = Guid.NewGuid();
        string dbName = $"finance-query-{Guid.NewGuid():N}";

        // Create data with system scope (bypasses write check)
        await using var writeDb = new FinanceDbContext(
            new DbContextOptionsBuilder<FinanceDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options, SystemBranchScope.Create());
        var accessibleGen = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), accessibleBranch,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-25));
        var foreignGen = MakeGeneration(
            Guid.NewGuid(), Guid.NewGuid(), inaccessibleBranch,
            InvoiceGenerationStatus.Pending, DateTimeOffset.UtcNow.AddHours(-25));
        writeDb.InvoiceGenerations.AddRange(accessibleGen, foreignGen);
        await writeDb.SaveChangesAsync();

        // Query with branch scope — only accessible branch visible
        await using var queryDb = new FinanceDbContext(
            new DbContextOptionsBuilder<FinanceDbContext>()
                .UseInMemoryDatabase(dbName)
                .Options, new RequestBranchScope(new[] { accessibleBranch }, false));
        var service = BuildService(queryDb);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(accessibleBranch, result[0].BranchId);
    }

    #endregion
}
