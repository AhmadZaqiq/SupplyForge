using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Sales.Contracts;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>
/// Integration tests for the P1 shipment lifecycle (SHP-011/013/014/020…023/
/// 030/031/032) on real SQL Server throwaway databases. Requirement IDs are
/// in every test name (NFR-051).
/// </summary>
public sealed class ShipmentLifecycleIntegrationTests : IAsyncLifetime
{
    private static readonly Guid BranchA = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid SalesOrderId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid CustomerId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid FulfillmentOrderId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid Line1 = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid Product1 = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private static readonly DateTimeOffset DispatchedAt = new(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);

    private readonly string _dbName;
    private ShippingDbContext _db = null!;

    public ShipmentLifecycleIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Shipping");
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
        _db = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA));
        await _db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private ShipmentService BuildService(
        FakeSalesStatusCommand? statusCommand = null,
        FakeSalesQuery? salesQuery = null) =>
        new(
            _db,
            new TestBranchGuard(new TestScope(BranchA)),
            new TestCurrentUser(),
            new TestIdempotencyStore(),
            new TestAuditWriter(),
            new TestSessionFactory(),
            TimeProvider.System,
            outbox: null,
            salesStatus: statusCommand,
            salesQuery: salesQuery);

    private async Task<Guid> CreateShipmentAsync(
        ShipmentService service, Guid? dispatchId = null, DateTimeOffset? dispatchedAt = null)
    {
        var command = new ShipmentDispatchCommand(
            1,
            dispatchId ?? Guid.NewGuid(),
            SalesOrderId,
            BranchA,
            CustomerId,
            FulfillmentOrderId,
            CarrierId: null,
            TrackingNumber: null,
            dispatchedAt ?? DispatchedAt,
            [new ShipmentDispatchLine(Line1, Product1, 1m)]);
        return await service.CreateFromDispatchAsync(command);
    }

    private async Task SeedMappingAsync(string carrierCode, string carrierStatus, ShipmentStatus common)
    {
        _db.CarrierStatusMappings.Add(new CarrierStatusMapping
        {
            Id = Guid.NewGuid(),
            CarrierCode = carrierCode,
            CarrierStatusCode = carrierStatus,
            CommonStatus = common,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await _db.SaveChangesAsync();
    }

    private async Task<Shipment> ReloadAsync(Guid shipmentId) =>
        await _db.Shipments.IgnoreQueryFilters().SingleAsync(s => s.Id == shipmentId);

    [Fact]
    public async Task SHP_011_Integration_SetTrackingNumber_PersistsNumberAndExpectedDate()
    {
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);
        var expected = DispatchedAt.AddDays(3);

        await service.SetTrackingNumberAsync(shipmentId, "TRK-99", expected, "trk-1");
        await service.SetTrackingNumberAsync(shipmentId, "TRK-99", expected, "trk-1");

        var shipment = await ReloadAsync(shipmentId);
        Assert.Equal("TRK-99", shipment.TrackingNumber);
        Assert.Equal(expected, shipment.ExpectedDeliveryDate);
    }

    [Fact]
    public async Task SHP_013_Integration_ShippingCost_PersistsFlagsAndValidates()
    {
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);

        await service.SetShippingCostAsync(shipmentId, 9.99m, 12.50m, billToCustomer: true, "cost-1");

        var shipment = await ReloadAsync(shipmentId);
        Assert.Equal(9.99m, shipment.EstimatedCost);
        Assert.Equal(12.50m, shipment.ActualCost);
        Assert.True(shipment.BillToCustomer);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.SetShippingCostAsync(shipmentId, -1m, null, false, "cost-2"));
        await Assert.ThrowsAsync<ArgumentException>(
            () => service.SetShippingCostAsync(shipmentId, 1.234m, null, false, "cost-3"));
    }

    [Fact]
    public async Task SHP_020_022_Integration_TrackingEvent_AdvancesStatusAndTimeline()
    {
        await SeedMappingAsync("DHL", "IN_TRANSIT", ShipmentStatus.InTransit);
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);

        var eventId = await service.RecordTrackingEventAsync(
            shipmentId, DispatchedAt.AddHours(2), "Hub 1", "DHL", "IN_TRANSIT");

        Assert.NotEqual(Guid.Empty, eventId);
        Assert.Equal(ShipmentStatus.InTransit, (await ReloadAsync(shipmentId)).Status);

        var timeline = await new ShipmentQueryService(_db).GetTimelineAsync(shipmentId);
        var entry = Assert.Single(timeline.Items);
        Assert.Equal("DHL", entry.CarrierCode);
        Assert.Equal("IN_TRANSIT", entry.CarrierStatusCode);
        Assert.Equal("InTransit", entry.MappedStatus);
        Assert.Equal("Hub 1", entry.Location);
    }

    [Fact]
    public async Task SHP_021_Integration_DuplicateTrackingEvent_IdempotentSingleRow()
    {
        await SeedMappingAsync("DHL", "IN_TRANSIT", ShipmentStatus.InTransit);
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);
        var occurredAt = DispatchedAt.AddHours(2);

        Guid first = await service.RecordTrackingEventAsync(
            shipmentId, occurredAt, "Hub 1", "DHL", "IN_TRANSIT");
        Guid second = await service.RecordTrackingEventAsync(
            shipmentId, occurredAt, "Hub 1", "DHL", "IN_TRANSIT");

        Assert.Equal(first, second);
        Assert.Equal(1, await _db.TrackingEvents.CountAsync(e => e.ShipmentId == shipmentId));
    }

    [Fact]
    public async Task SHP_021_Integration_OutOfOrderEvent_NoStatusRegression()
    {
        await SeedMappingAsync("DHL", "IN_TRANSIT", ShipmentStatus.InTransit);
        await SeedMappingAsync("DHL", "LABEL", ShipmentStatus.LabelReady);
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);

        await service.RecordTrackingEventAsync(
            shipmentId, DispatchedAt.AddHours(5), null, "DHL", "IN_TRANSIT");
        await service.RecordTrackingEventAsync(
            shipmentId, DispatchedAt.AddHours(1), null, "DHL", "LABEL");

        Assert.Equal(ShipmentStatus.InTransit, (await ReloadAsync(shipmentId)).Status);
        Assert.Equal(2, (await new ShipmentQueryService(_db).GetTimelineAsync(shipmentId)).Items.Count);
    }

    [Fact]
    public async Task SHP_022_Integration_UnmappedCarrierStatus_Rejected()
    {
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RecordTrackingEventAsync(
                shipmentId, DispatchedAt.AddHours(1), null, "DHL", "MYSTERY"));

        Assert.Contains("No carrier status mapping", ex.Message);
        Assert.Equal(ShipmentStatus.Created, (await ReloadAsync(shipmentId)).Status);
    }

    [Fact]
    public async Task SHP_030_Integration_ConfirmDelivery_RequiresProofAndPersistsEvidence()
    {
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.ConfirmDeliveryAsync(shipmentId, "", DispatchedAt.AddDays(1), "SIG-1", "dlv-bad"));

        await service.ConfirmDeliveryAsync(
            shipmentId, "Jane Receiver", DispatchedAt.AddDays(1), "SIG-1", "dlv-1");

        var shipment = await ReloadAsync(shipmentId);
        Assert.Equal(ShipmentStatus.Delivered, shipment.Status);
        Assert.Equal("Jane Receiver", shipment.DeliveryProofName);
        Assert.Equal("SIG-1", shipment.DeliveryProofReference);
        Assert.Equal(DispatchedAt.AddDays(1), shipment.DeliveredAt);
    }

    [Fact]
    public async Task SHP_031_Integration_AllShipmentsDelivered_AdvancesSalesOrderDelivered()
    {
        var statusCommand = new FakeSalesStatusCommand();
        var salesQuery = new FakeSalesQuery { Status = "Shipped" };
        var service = BuildService(statusCommand, salesQuery);
        Guid first = await CreateShipmentAsync(service);
        Guid second = await CreateShipmentAsync(service);

        await service.ConfirmDeliveryAsync(first, "Ann", DispatchedAt.AddDays(1), "S1", "dlv-a");
        Assert.Empty(statusCommand.Calls);

        await service.ConfirmDeliveryAsync(second, "Bob", DispatchedAt.AddDays(1), "S2", "dlv-b");
        var call = Assert.Single(statusCommand.Calls);
        Assert.Equal(SalesOrderId, call.SalesOrderId);
        Assert.Equal(SalesOrderStatusCodes.Delivered, call.TargetStatus);
    }

    [Fact]
    public async Task SHP_032_Integration_DeliveryFailure_RetryThenReturned()
    {
        await SeedMappingAsync("DHL", "IN_TRANSIT", ShipmentStatus.InTransit);
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);
        await service.RecordTrackingEventAsync(
            shipmentId, DispatchedAt.AddHours(2), null, "DHL", "IN_TRANSIT");

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.RecordDeliveryFailureAsync(shipmentId, "Nobody home", null, false, "fail-bad"));

        await service.RecordDeliveryFailureAsync(
            shipmentId, "Nobody home", DispatchedAt.AddDays(2), markedReturned: false, "fail-1");
        var failed = await ReloadAsync(shipmentId);
        Assert.Equal(ShipmentStatus.DeliveryFailed, failed.Status);
        Assert.Equal(DispatchedAt.AddDays(2), failed.NextRetryDate);
        Assert.Equal("Nobody home", failed.DeliveryFailureReason);

        await service.RecordDeliveryFailureAsync(
            shipmentId, "Refused at door", null, markedReturned: true, "fail-2");
        var returned = await ReloadAsync(shipmentId);
        Assert.Equal(ShipmentStatus.Returned, returned.Status);
        Assert.Null(returned.NextRetryDate);
    }

    [Fact]
    public async Task SHP_014_Integration_Cancel_BeforePickupAllowed_AfterPickupRejected()
    {
        await SeedMappingAsync("DHL", "PICKED_UP", ShipmentStatus.PickedUp);
        var service = BuildService();

        Guid early = await CreateShipmentAsync(service);
        await service.CancelShipmentAsync(early, "Customer cancelled", "cancel-1");
        Assert.Equal(ShipmentStatus.Cancelled, (await ReloadAsync(early)).Status);

        Guid pickedUp = await CreateShipmentAsync(service);
        await service.RecordTrackingEventAsync(
            pickedUp, DispatchedAt.AddHours(1), null, "DHL", "PICKED_UP");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CancelShipmentAsync(pickedUp, null, "cancel-2"));
        Assert.Contains("no cancel after pickup", ex.Message);
    }

    [Fact]
    public async Task SHP_014_Integration_AllPrdStatusesPresent_ForwardLifecycleAdvances()
    {
        var expected = new[]
        {
            ShipmentStatus.Created, ShipmentStatus.LabelReady, ShipmentStatus.PickedUp,
            ShipmentStatus.InTransit, ShipmentStatus.OutForDelivery, ShipmentStatus.Delivered,
            ShipmentStatus.DeliveryFailed, ShipmentStatus.Returned, ShipmentStatus.Exception,
            ShipmentStatus.Cancelled,
        };
        Assert.Equal(expected, Enum.GetValues<ShipmentStatus>());

        await SeedMappingAsync("DHL", "LABEL_READY", ShipmentStatus.LabelReady);
        await SeedMappingAsync("DHL", "PICKED_UP", ShipmentStatus.PickedUp);
        await SeedMappingAsync("DHL", "IN_TRANSIT", ShipmentStatus.InTransit);
        await SeedMappingAsync("DHL", "OUT_FOR_DELIVERY", ShipmentStatus.OutForDelivery);
        await SeedMappingAsync("DHL", "DELIVERED", ShipmentStatus.Delivered);
        var service = BuildService();

        Guid id = await CreateShipmentAsync(service);
        Assert.Equal(ShipmentStatus.Created, (await ReloadAsync(id)).Status);

        await service.RecordTrackingEventAsync(id, DispatchedAt.AddMinutes(5), null, "DHL", "LABEL_READY");
        Assert.Equal(ShipmentStatus.LabelReady, (await ReloadAsync(id)).Status);
        await service.RecordTrackingEventAsync(id, DispatchedAt.AddMinutes(10), null, "DHL", "PICKED_UP");
        Assert.Equal(ShipmentStatus.PickedUp, (await ReloadAsync(id)).Status);
        await service.RecordTrackingEventAsync(id, DispatchedAt.AddMinutes(15), null, "DHL", "IN_TRANSIT");
        Assert.Equal(ShipmentStatus.InTransit, (await ReloadAsync(id)).Status);
        await service.RecordTrackingEventAsync(id, DispatchedAt.AddMinutes(20), null, "DHL", "OUT_FOR_DELIVERY");
        Assert.Equal(ShipmentStatus.OutForDelivery, (await ReloadAsync(id)).Status);

        // P1 manual mode (SHP-014/030): a tracking event cannot mark Delivered —
        // Delivered requires SHP-030 confirmation with proof. The status stays OutForDelivery.
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.RecordTrackingEventAsync(id, DispatchedAt.AddMinutes(25), null, "DHL", "DELIVERED"));
        Assert.Contains("SHP-030", ex.Message);
        Assert.Equal(ShipmentStatus.OutForDelivery, (await ReloadAsync(id)).Status);
    }

    [Fact]
    public async Task SHP_022_Integration_MappingUpsert_CreateThenUpdate()
    {
        var service = BuildService();

        Guid created = await service.UpsertCarrierStatusMappingAsync(
            "UPS", "IN_TRANSIT", ShipmentStatus.InTransit, "map-1");
        Guid updated = await service.UpsertCarrierStatusMappingAsync(
            "UPS", "IN_TRANSIT", ShipmentStatus.OutForDelivery, "map-2");

        Assert.Equal(created, updated);
        var mappings = await new ShipmentQueryService(_db).GetCarrierStatusMappingsAsync();
        var row = Assert.Single(mappings, m => m.CarrierCode == "UPS");
        Assert.Equal("OutForDelivery", row.CommonStatus);
    }

    [Fact]
    public async Task SHP_023_Integration_OverdueByExpectedDate_FlaggedExceptionOnce()
    {
        var service = BuildService();
        Guid shipmentId = await CreateShipmentAsync(service);
        await service.SetTrackingNumberAsync(
            shipmentId, "TRK-1", DispatchedAt.AddDays(1), "trk-overdue");

        int flagged = await service.DetectOverdueExceptionsAsync(DispatchedAt.AddDays(2));

        Assert.Equal(1, flagged);
        var shipment = await ReloadAsync(shipmentId);
        Assert.Equal(ShipmentStatus.Exception, shipment.Status);
        Assert.Contains("Expected delivery date", shipment.ExceptionReason);

        Assert.Equal(0, await service.DetectOverdueExceptionsAsync(DispatchedAt.AddDays(2)));
    }

    [Fact]
    public async Task SHP_023_Integration_NoUpdateBeyondWindow_FlaggedException()
    {
        await SeedMappingAsync("DHL", "PICKED_UP", ShipmentStatus.PickedUp);
        var service = BuildService();
        var dispatchedAt = new DateTimeOffset(2026, 12, 1, 9, 30, 0, TimeSpan.Zero);
        Guid shipmentId = await CreateShipmentAsync(service, dispatchedAt: dispatchedAt);
        await service.RecordTrackingEventAsync(
            shipmentId, dispatchedAt.AddHours(1), null, "DHL", "PICKED_UP");

        int flagged = await service.DetectOverdueExceptionsAsync(DispatchedAt);

        Assert.Equal(1, flagged);
        Assert.Equal(ShipmentStatus.Exception, (await ReloadAsync(shipmentId)).Status);
    }

    [Fact]
    public async Task PLT_072_Shipment_ConcurrentTracking_TranslatesToInvalidOperationException()
    {
        var service = BuildService();
        var shipmentId = await CreateShipmentAsync(service);

        var throwing = new ConcurrencyThrowingShippingContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA), throwCount: 1);

        var svc = new ShipmentService(
            throwing,
            new TestBranchGuard(new TestScope(BranchA)),
            new TestCurrentUser(),
            new TestIdempotencyStore(),
            new TestAuditWriter(),
            new TestSessionFactory(),
            TimeProvider.System);

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            svc.SetTrackingNumberAsync(shipmentId, "TRK-PLT", DispatchedAt.AddDays(1), "plt-072-ship"));

        Assert.Same(typeof(DbUpdateConcurrencyException), ex.InnerException?.GetType());
        Assert.Contains("concurrency conflict", ex.Message);

        await throwing.DisposeAsync();
    }

    [Fact]
    public async Task PLT_072_Shipment_RealConcurrency_TwoContexts_ThrowsDbUpdateConcurrencyException()
    {
        var shipmentId = Guid.NewGuid();
        await using var seed = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA));
        seed.Shipments.Add(new Shipment
        {
            Id = shipmentId,
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = BranchA,
            CustomerId = Guid.NewGuid(),
            FulfillmentOrderId = Guid.NewGuid(),
            Status = ShipmentStatus.Created,
            DispatchedAt = DispatchedAt,
            CreatedAt = DispatchedAt,
            UpdatedAt = DispatchedAt,
        });
        await seed.SaveChangesAsync();

        await using var ctxA = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA));
        await using var ctxB = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA));

        var shipmentA = await ctxA.Shipments.FirstAsync(s => s.Id == shipmentId);
        var shipmentB = await ctxB.Shipments.FirstAsync(s => s.Id == shipmentId);

        shipmentB.TrackingNumber = "CTX-B-TRACKING";
        shipmentB.UpdatedAt = DispatchedAt.AddDays(1);
        await ctxB.SaveChangesAsync();

        shipmentA.TrackingNumber = "CTX-A-TRACKING";
        shipmentA.UpdatedAt = DispatchedAt.AddDays(1);
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxA.SaveChangesAsync());

        await using var verify = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA));
        var persisted = await verify.Shipments.FirstAsync(s => s.Id == shipmentId);
        Assert.Equal("CTX-B-TRACKING", persisted.TrackingNumber);
    }

    private sealed class ConcurrencyThrowingShippingContext : ShippingDbContext
    {
        private int _remaining;
        public ConcurrencyThrowingShippingContext(
            DbContextOptions<ShippingDbContext> options,
            ICurrentBranchScope scope,
            int throwCount)
            : base(options, scope)
        {
            _remaining = throwCount;
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (_remaining-- > 0)
            {
                throw new DbUpdateConcurrencyException("simulated concurrency conflict");
            }
            return base.SaveChangesAsync(cancellationToken);
        }
    }
}
