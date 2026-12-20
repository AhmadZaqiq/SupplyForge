using Microsoft.EntityFrameworkCore;
using SupplyForge.Host.Data;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Sales;
using SupplyForge.Sales.Infrastructure.Data;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// MOD-TXN-01 / MOD-TXN-04 for the Sales module: proves the Sales DbContext is
/// enlisted in the same ambient transaction as Platform Core (idempotency +
/// audit). A Sales insert and a Platform Core audit row commit or roll back
/// together — one shared connection, one transaction (ADR-003 Option B).
/// </summary>
public sealed class SalesAmbientTransactionTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            // xUnit does not call DisposeAsync when InitializeAsync throws:
            // drop the half-created throwaway database here instead.
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("SalesAmbient");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            await pc.Database.MigrateAsync();
        }

        await using (var sales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create()))
        {
            await sales.Database.MigrateAsync();
        }
    }

    public async Task DisposeAsync()
    {
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private static AuditLog Audit(string action) => new()
    {
        Id = Guid.NewGuid(),
        OccurredAt = DateTimeOffset.UtcNow,
        ActorType = "mod-txn-test",
        Action = action,
        EntityType = "SalesOrder",
        DetailsJson = null,
    };

    private static SalesOrder Order(Guid branch) => new()
    {
        Id = Guid.NewGuid(),
        BranchId = branch,
        CustomerId = Guid.NewGuid(),
        Status = SalesOrderStatus.Draft,
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task MOD_TXN_01_Sales_JoinsPlatformCore_OnOneConnection()
    {
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var sales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        var factory = new AmbientDbSessionFactory(sales, pc);

        await using var session = await factory.BeginAsync();

        // MOD-TXN-01/04: the Sales and Platform Core contexts run on ONE
        // physical connection with ONE transaction.
        Assert.Same(sales.Database.GetDbConnection(), pc.Database.GetDbConnection());

        await session.RollbackAsync();
    }

    [Fact]
    public async Task MOD_TXN_04_SalesCommit_PersistsOrderAndAuditTogether()
    {
        var branch = Guid.NewGuid();
        var tag = $"salescommit.{Guid.NewGuid():N}";
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var sales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        var factory = new AmbientDbSessionFactory(sales, pc);

        await using (var session = await factory.BeginAsync())
        {
            sales.SalesOrders.Add(Order(branch));
            await sales.SaveChangesAsync();
            pc.AuditLogs.Add(Audit($"{tag}.audit"));
            await pc.SaveChangesAsync();
            await session.CommitAsync();
        }

        await using var checkPc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var checkSales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        Assert.Equal(1, await checkSales.SalesOrders.CountAsync(o => o.BranchId == branch));
        Assert.Equal(1, await checkPc.AuditLogs.CountAsync(a => a.Action == $"{tag}.audit"));

        await checkPc.AuditLogs.Where(a => a.Action == $"{tag}.audit").ExecuteDeleteAsync();
    }

    [Fact]
    public async Task MOD_TXN_05_SalesRollback_LeavesNoOrderOrAuditRow()
    {
        // The decisive MOD-TXN-01 proof: WITHOUT Sales enlisted in the ambient
        // session, the Sales insert (its own connection, auto-committed) would
        // survive the rollback while the audit row is rolled back. With Sales
        // enlisted, BOTH roll back — no orphan Sales order.
        var branch = Guid.NewGuid();
        var tag = $"salesrollback.{Guid.NewGuid():N}";
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var sales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        var factory = new AmbientDbSessionFactory(sales, pc);

        await using (var session = await factory.BeginAsync())
        {
            sales.SalesOrders.Add(Order(branch));
            await sales.SaveChangesAsync();
            pc.AuditLogs.Add(Audit($"{tag}.audit"));
            await pc.SaveChangesAsync();
            await session.RollbackAsync();
        }

        await using var checkPc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var checkSales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        Assert.Equal(0, await checkSales.SalesOrders.CountAsync(o => o.BranchId == branch));
        Assert.Equal(0, await checkPc.AuditLogs.CountAsync(a => a.Action == $"{tag}.audit"));
    }

    [Fact]
    public async Task MOD_TXN_05_SalesDisposeWithoutCommit_RollsBackOrderAndAudit()
    {
        var branch = Guid.NewGuid();
        var tag = $"salesdispose.{Guid.NewGuid():N}";
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var sales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        var factory = new AmbientDbSessionFactory(sales, pc);

        await using (var session = await factory.BeginAsync())
        {
            sales.SalesOrders.Add(Order(branch));
            await sales.SaveChangesAsync();
            pc.AuditLogs.Add(Audit($"{tag}.audit"));
            await pc.SaveChangesAsync();
            // Dispose without commit ⇒ rollback (ADR-003).
        }

        await using var checkPc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var checkSales = new SalesDbContext(ThrowawayDatabase.Sales(_dbName), SystemBranchScope.Create());
        Assert.Equal(0, await checkSales.SalesOrders.CountAsync(o => o.BranchId == branch));
        Assert.Equal(0, await checkPc.AuditLogs.CountAsync(a => a.Action == $"{tag}.audit"));
    }
}