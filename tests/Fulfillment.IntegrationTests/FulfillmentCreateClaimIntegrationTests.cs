using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// INC2 (FUL-001/FUL-010/FUL-011/FUL-003, BRN-011): fulfillment order creation
/// from confirmed reservations — one order per warehouse, pick list in
/// location-path order, idempotent replay, draft/no-reservation rejection,
/// foreign-branch fail-closed — plus claim-to-floor semantics. Requirement
/// IDs in test names (NFR-051).
/// </summary>
public sealed class FulfillmentCreateClaimIntegrationTests : IAsyncLifetime
{
    private readonly FulfillmentTestFixture _fx = new();

    public Task InitializeAsync() => _fx.InitializeAsync();

    public Task DisposeAsync() => _fx.DisposeAsync();

    [Fact]
    public async Task FUL_001_Create_OneOrderPerWarehouse_PickListInPathOrder()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
        [
            (_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationB2Id, 4m),
            (_fx.Product2Id, _fx.Warehouse1Id, _fx.LocationA1Id, 2m),
            (_fx.Product1Id, _fx.Warehouse2Id, _fx.LocationWh2Id, 7m),
        ], requestedDelivery: DateTimeOffset.UtcNow.AddDays(2));

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        var ids = await service.CreateFromSalesOrderAsync(soId, "create-1");

        Assert.Equal(2, ids.Count);
        var orders = await query.GetOrdersBySalesOrderAsync(soId);
        Assert.Equal(2, orders.Items.Count);
        Assert.All(orders.Items, o => Assert.Equal(FulfillmentOrderStatus.Pending, o.Status));

        var wh1 = orders.Items.Single(o => o.WarehouseId == _fx.Warehouse1Id);
        Assert.Equal(DateTimeOffset.UtcNow.AddDays(2).Date, wh1.RequestedDelivery!.Value.Date);
        Assert.False(wh1.IsLate);
        // FUL-010: path order — location A1 before B2 regardless of seed order.
        Assert.Equal(["A1", "B2"], wh1.Lines.Select(l => l.LocationCode).ToArray());
        Assert.Equal(2m, wh1.Lines[0].QtyReserved);
        Assert.Equal(4m, wh1.Lines[1].QtyReserved);
        Assert.All(wh1.Lines, l => Assert.Equal(0m, l.QtyPicked));
    }

    [Fact]
    public async Task FUL_001_Create_IdempotentReplay_ReturnsSameOrders_NoDuplicates()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 3m)]);

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        var first = await service.CreateFromSalesOrderAsync(soId, "create-replay");
        var second = await service.CreateFromSalesOrderAsync(soId, "create-replay");
        var third = await service.CreateFromSalesOrderAsync(soId, "create-replay-other-key");

        Assert.Equal(first, second);
        Assert.Equal(first, third);

        await using var db = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        Assert.Equal(1, await db.FulfillmentOrders.CountAsync(o => o.SalesOrderId == soId));
    }

    [Fact]
    public async Task FUL_001_Create_DraftOrder_Rejected()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 1m)],
            status: SupplyForge.Sales.SalesOrderStatus.Draft);

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateFromSalesOrderAsync(soId, "create-draft"));
        Assert.Contains("FUL-001", ex.Message);
    }

    [Fact]
    public async Task FUL_001_Create_NoReservations_Rejected()
    {
        var soId = await _fx.SeedConfirmedOrderAsync([]);
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateFromSalesOrderAsync(soId, "create-empty"));
        Assert.Contains("FUL-001", ex.Message);
    }

    [Fact]
    public async Task BRN_011_Create_ForeignBranchScope_Rejected_NoRows()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 1m)]);

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.OtherBranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateFromSalesOrderAsync(soId, "create-foreign"));
        Assert.Contains("BRN-011", ex.Message);

        await using var db = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        Assert.Equal(0, await db.FulfillmentOrders.CountAsync(o => o.SalesOrderId == soId));
    }

    [Fact]
    public async Task FUL_011_Claim_ReleasesToFloorAndAssigns_SecondClaimFailsClosed()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 5m)]);
        Guid orderId;
        using (var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId)))
        {
            var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
            var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
            orderId = (await service.CreateFromSalesOrderAsync(soId, "create-claim")).Single();

            await service.ClaimAsync(orderId, "claim-1");

            var claimed = await query.GetOrderAsync(orderId);
            Assert.Equal(FulfillmentOrderStatus.Released, claimed!.Status);
            Assert.Equal(_fx.UserId, claimed.AssignedUserId);

            // Same-user re-claim is a no-op success (idempotent by key or by state).
            await service.ClaimAsync(orderId, "claim-1");
            await service.ClaimAsync(orderId, "claim-1b");
        }

        // Another operator holds the claim (fresh context, then a fresh scope
        // so no tracked entity masks the reseeded assignment).
        await using (var db = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create()))
        {
            var row = await db.FulfillmentOrders.SingleAsync(o => o.Id == orderId);
            row.AssignedUserId = _fx.OtherUserId;
            await db.SaveChangesAsync();
        }

        using var scope2 = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service2 = scope2.ServiceProvider.GetRequiredService<FulfillmentService>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service2.ClaimAsync(orderId, "claim-2"));
        Assert.Contains("FUL-011", ex.Message);
    }

    [Fact]
    public async Task FUL_003_PastDueOrder_FlagsLate()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 1m)],
            requestedDelivery: DateTimeOffset.UtcNow.AddDays(-1));

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        var orderId = (await service.CreateFromSalesOrderAsync(soId, "create-late")).Single();
        var order = await query.GetOrderAsync(orderId);

        Assert.True(order!.IsLate);
    }
}
