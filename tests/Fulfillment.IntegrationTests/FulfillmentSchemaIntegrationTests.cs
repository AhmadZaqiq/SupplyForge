using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// A4-1 skeleton smoke tests (FUL-001/FUL-002, BRN-010): the Fulfillment
/// schema migrates from scratch on a throwaway database, branch-owned roots
/// are hidden from a foreign-branch scope, and a write outside the caller's
/// scope is rejected fail-closed. Requirement IDs in test names (NFR-051).
/// </summary>
public sealed class FulfillmentSchemaIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private readonly Guid _branchId = Guid.NewGuid();
    private readonly Guid _otherBranchId = Guid.NewGuid();

    public FulfillmentSchemaIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FulfillSchema");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        await ThrowawayDatabase.CreateAsync(_dbName);
        await using var db = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
        await db.Database.MigrateAsync();
        Assert.False(db.Database.HasPendingModelChanges());
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    [Fact]
    public async Task BRN_010_Integration_ForeignBranchOrder_HiddenAndWriteRejected()
    {
        var orderId = Guid.NewGuid();
        await using (var system = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create()))
        {
            system.FulfillmentOrders.Add(new FulfillmentOrder
            {
                Id = orderId,
                SalesOrderId = Guid.NewGuid(),
                BranchId = _branchId,
                WarehouseId = Guid.NewGuid(),
                Status = FulfillmentOrderStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await system.SaveChangesAsync();
        }

        // Foreign-branch scope sees nothing (query filter, BRN-011).
        await using (var foreign = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName),
            new RequestBranchScope(new[] { _otherBranchId }, isCompanyWide: false)))
        {
            Assert.Equal(0, await foreign.FulfillmentOrders.CountAsync());
        }

        // Own-branch scope sees it; a write for the other branch fails closed.
        await using var own = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName),
            new RequestBranchScope(new[] { _branchId }, isCompanyWide: false));
        Assert.Equal(1, await own.FulfillmentOrders.CountAsync());

        own.FulfillmentOrders.Add(new FulfillmentOrder
        {
            Id = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = _otherBranchId,
            WarehouseId = Guid.NewGuid(),
            Status = FulfillmentOrderStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await Assert.ThrowsAsync<InvalidOperationException>(() => own.SaveChangesAsync());
    }
}
