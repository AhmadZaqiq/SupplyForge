using Microsoft.EntityFrameworkCore;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Data;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>
/// NFR-023 (P1A): paginated lists. Shipping GetShipmentsBySalesOrderAsync and
/// GetTimelineAsync are offset-paged (1-based page, default 20, max 100,
/// deterministic ORDER BY with unique Id tie-breaker, pre-paging total).
/// Requirement IDs in every test name (NFR-051). Service-level on real SQL
/// Server throwaway databases. Uses the project's branch-scoped TestScope.
/// </summary>
public sealed class NFR_023_ShippingPagingIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName = ThrowawayDatabase.NewName("NFR023Ship");
    private readonly Guid _branchId = Guid.NewGuid();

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

    private ShippingDbContext NewDb() =>
        new(ThrowawayDatabase.Shipping(_dbName), new TestScope(_branchId));

    private Shipment NewShipment(Guid salesOrderId, DateTimeOffset dispatchedAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = salesOrderId,
            BranchId = _branchId,
            CustomerId = Guid.NewGuid(),
            FulfillmentOrderId = Guid.NewGuid(),
            DispatchedAt = dispatchedAt,
            CreatedAt = dispatchedAt,
            UpdatedAt = dispatchedAt,
        };

    private TrackingEvent NewEvent(Guid shipmentId, DateTimeOffset occurredAt) =>
        new()
        {
            Id = Guid.NewGuid(),
            ShipmentId = shipmentId,
            BranchId = _branchId,
            OccurredAt = occurredAt,
            Location = "Hub 1",
            CarrierCode = "DHL",
            CarrierStatusCode = "IN_TRANSIT",
            MappedStatus = ShipmentStatus.InTransit,
            CreatedAt = occurredAt,
        };

    [Fact]
    public async Task NFR_023_Shipping_BySalesOrder_Default20_Max_Rejected_Stable_AndLastEmpty()
    {
        var salesOrderId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            for (var i = 0; i < 25; i++)
            {
                db.Shipments.Add(NewShipment(salesOrderId, DateTimeOffset.UtcNow.AddDays(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new ShipmentQueryService(readDb);

        var def = await query.GetShipmentsBySalesOrderAsync(salesOrderId);
        Assert.Equal(20, def.Items.Count);
        Assert.Equal(25, def.TotalCount);

        var max = await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 1, pageSize: 100);
        Assert.Equal(25, max.Items.Count); // all rows fit in one 100-page
        Assert.Equal(25, max.TotalCount);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 1, pageSize: 101));

        var ground = await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 1, pageSize: 100);
        var expected = ground.Items.Select(s => s.Id).ToList();
        var p1 = await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 1, pageSize: 20);
        var p2 = await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 2, pageSize: 20);
        Assert.Equal(expected, p1.Items.Select(s => s.Id).Concat(p2.Items.Select(s => s.Id)).ToList());
        Assert.Empty(p1.Items.Intersect(p2.Items));
        Assert.Equal(5, (await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 2, pageSize: 20)).Items.Count);
        Assert.Empty((await query.GetShipmentsBySalesOrderAsync(salesOrderId, page: 3, pageSize: 20)).Items);
    }

    [Fact]
    public async Task NFR_023_Shipping_Timeline_Default20_Max_Rejected_Stable_AndLastEmpty()
    {
        var shipmentId = Guid.NewGuid();
        await using (var db = NewDb())
        {
            var seed = NewShipment(Guid.NewGuid(), DateTimeOffset.UtcNow);
            seed.Id = shipmentId;
            db.Shipments.Add(seed);
            await db.SaveChangesAsync();
            for (var i = 0; i < 25; i++)
            {
                db.TrackingEvents.Add(NewEvent(shipmentId, DateTimeOffset.UtcNow.AddHours(i)));
            }
            await db.SaveChangesAsync();
        }

        await using var readDb = NewDb();
        var query = new ShipmentQueryService(readDb);

        var def = await query.GetTimelineAsync(shipmentId);
        Assert.Equal(20, def.Items.Count);
        Assert.Equal(25, def.TotalCount);

        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(
            () => query.GetTimelineAsync(shipmentId, page: 1, pageSize: 101));

        var ground = await query.GetTimelineAsync(shipmentId, page: 1, pageSize: 100);
        var expected = ground.Items.Select(e => e.Id).ToList();
        var p1 = await query.GetTimelineAsync(shipmentId, page: 1, pageSize: 20);
        var p2 = await query.GetTimelineAsync(shipmentId, page: 2, pageSize: 20);
        Assert.Equal(expected, p1.Items.Select(e => e.Id).Concat(p2.Items.Select(e => e.Id)).ToList());
        Assert.Empty(p1.Items.Intersect(p2.Items));
        Assert.Equal(5, (await query.GetTimelineAsync(shipmentId, page: 2, pageSize: 20)).Items.Count);
        Assert.Empty((await query.GetTimelineAsync(shipmentId, page: 3, pageSize: 20)).Items);
    }
}