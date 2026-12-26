using Microsoft.EntityFrameworkCore;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// NFR-070 (P1A): Timestamps UTC; display company timezone.
/// Proves that <see cref="DateTimeOffset.UtcNow"/> values assigned to
/// <see cref="DateTimeOffset"/> entity properties are persisted with UTC
/// offset (+00:00) in SQL Server <c>datetimeoffset</c> columns, and that
/// the offset survives a round-trip through EF Core + SQL Server.
/// </summary>
public sealed class NFR_070_UtcTimestampTests : IAsyncLifetime
{
    private readonly string _dbName;

    public NFR_070_UtcTimestampTests()
    {
        _dbName = ThrowawayDatabase.NewName("NFR070");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            await using var db = new FulfillmentDbContext(
                ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
            await db.Database.MigrateAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    /// <summary>
    /// Dispatch.DispatchedAt is set to DateTimeOffset.UtcNow in production
    /// code (FulfillmentService.PackDispatch.cs:332). This test proves the
    /// UTC offset is persisted and read back correctly from SQL Server.
    /// </summary>
    [Fact]
    public async Task NFR_070_Integration_DispatchDispatchedAt_PersistedAsUtc()
    {
        var branchId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var dispatchedAt = new DateTimeOffset(2026, 12, 26, 10, 30, 0, TimeSpan.Zero);

        await using var db = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());

        var order = new FulfillmentOrder
        {
            Id = orderId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            WarehouseId = Guid.NewGuid(),
            Status = "Pending",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        db.FulfillmentOrders.Add(order);

        var dispatch = new Dispatch
        {
            Id = dispatchId,
            FulfillmentOrderId = orderId,
            SalesOrderId = order.SalesOrderId,
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = "Dispatched",
            DispatchedAt = dispatchedAt,
        };
        db.Dispatches.Add(dispatch);

        await db.SaveChangesAsync();

        // Read back from a fresh context to prove SQL Server round-trip.
        await using var db2 = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
        var stored = await db2.Dispatches.SingleAsync(d => d.Id == dispatchId);

        // Offset must be +00:00 (UTC), never local time.
        Assert.Equal(TimeSpan.Zero, stored.DispatchedAt.Offset);
        Assert.Equal(dispatchedAt.UtcDateTime, stored.DispatchedAt.UtcDateTime);
        Assert.Equal(dispatchedAt, stored.DispatchedAt);
    }

    /// <summary>
    /// FulfillmentOrder.CreatedAt is set to DateTimeOffset.UtcNow in
    /// production code. Proves the UTC offset persists for CreatedAt too.
    /// </summary>
    [Fact]
    public async Task NFR_070_Integration_FulfillmentOrderCreatedAt_PersistedAsUtc()
    {
        var branchId = Guid.NewGuid();
        var orderId = Guid.NewGuid();
        var createdAt = new DateTimeOffset(2026, 12, 26, 8, 0, 0, TimeSpan.Zero);

        await using var db = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());

        var order = new FulfillmentOrder
        {
            Id = orderId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            WarehouseId = Guid.NewGuid(),
            Status = "Pending",
            CreatedAt = createdAt,
        };
        db.FulfillmentOrders.Add(order);

        await db.SaveChangesAsync();

        await using var db2 = new FulfillmentDbContext(
            ThrowawayDatabase.Fulfillment(_dbName), SystemBranchScope.Create());
        var stored = await db2.FulfillmentOrders.SingleAsync(o => o.Id == orderId);

        Assert.Equal(TimeSpan.Zero, stored.CreatedAt.Offset);
        Assert.Equal(createdAt.UtcDateTime, stored.CreatedAt.UtcDateTime);
        Assert.Equal(createdAt, stored.CreatedAt);
    }
}
