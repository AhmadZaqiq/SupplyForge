using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Data;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// NFR-023 (P1A): paginated lists. Fulfillment GetOrdersBySalesOrderAsync
/// is offset-paged (1-based page, default 20, max 100, deterministic ORDER
/// BY WarehouseId/Id with unique tie-breaker, pre-paging total). Requirement
/// IDs in every test name (NFR-051). Service-level on real SQL Server
/// throwaway databases.
/// </summary>
public sealed class NFR_023_FulfillmentPagingIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName = ThrowawayDatabase.NewName("NFR023Ful");

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            await using var db = NewDb();
            await db.Database.MigrateAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private sealed record CompanyScope : ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds => [];
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide => true;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid branchId) => true;
    }

    private FulfillmentDbContext NewDb() =>
        new(ThrowawayDatabase.Fulfillment(_dbName), new CompanyScope());

    private FulfillmentQueryService NewQuery() =>
        new(NewDb(), new BranchGuard(new CompanyScope()));

    private static FulfillmentOrder NewOrder(Guid salesOrderId, Guid warehouseId, DateTimeOffset createdAt) =>
        new() { Id = Guid.NewGuid(), SalesOrderId = salesOrderId, BranchId = warehouseId, WarehouseId = warehouseId, CreatedAt = createdAt };

    [Fact]
    public async Task NFR_023_Fulfillment_BySalesOrder_Default20_And_Total()
    {
        var salesOrderId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.FulfillmentOrders.Add(NewOrder(salesOrderId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var page = await new FulfillmentQueryService(readDb, new BranchGuard(new CompanyScope()))
            .GetOrdersBySalesOrderAsync(salesOrderId);

        Assert.Equal(20, page.Items.Count);
        Assert.Equal(25, page.TotalCount);
        Assert.Equal(1, page.Page);
        Assert.Equal(20, page.PageSize);
    }

    [Fact]
    public async Task NFR_023_Fulfillment_BySalesOrder_Max100_AndRejected101()
    {
        var salesOrderId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 120; i++)
            {
                db.FulfillmentOrders.Add(NewOrder(salesOrderId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new FulfillmentQueryService(readDb, new BranchGuard(new CompanyScope()));
        var page = await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 1, pageSize: 100);
        Assert.Equal(100, page.Items.Count);
        Assert.Equal(120, page.TotalCount);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => query.GetOrdersBySalesOrderAsync(salesOrderId, page: 1, pageSize: 101));
    }

    [Fact]
    public async Task NFR_023_Fulfillment_BySalesOrder_StableOrdering_AndLastEmptyPage()
    {
        var salesOrderId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.FulfillmentOrders.Add(NewOrder(salesOrderId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new FulfillmentQueryService(readDb, new BranchGuard(new CompanyScope()));

        var ground = await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 1, pageSize: 100);
        var expected = ground.Items.Select(o => o.Id).ToList();

        var p1 = await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 1, pageSize: 20);
        var p2 = await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 2, pageSize: 20);
        Assert.Equal(expected, p1.Items.Select(o => o.Id).Concat(p2.Items.Select(o => o.Id)).ToList());
        Assert.Empty(p1.Items.Intersect(p2.Items));

        Assert.Equal(5, (await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 2, pageSize: 20)).Items.Count);
        Assert.Empty((await query.GetOrdersBySalesOrderAsync(salesOrderId, page: 3, pageSize: 20)).Items);
    }
}