using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Sales.Infrastructure;
using SupplyForge.Sales.Infrastructure.Data;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// INC4 (FUL-020…035, FUL-040, SAL-051, SAL-031): packing from picked goods,
/// dispatch TXN1 (consume + Dispatch row + outbox + Sales status), partial
/// dispatch, and the SAL-051 cancel guard with its FUL-040 release path.
/// Requirement IDs in test names (NFR-051).
/// </summary>
public sealed class FulfillmentPackDispatchIntegrationTests : IAsyncLifetime
{
    private readonly FulfillmentTestFixture _fx = new();

    public Task InitializeAsync() => _fx.InitializeAsync();

    public Task DisposeAsync() => _fx.DisposeAsync();

    private async Task<(Guid OrderId, Guid LineId, Guid SalesOrderId)> CreatePickedAsync(
        IServiceScope scope,
        int qty,
        string keyPrefix)
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, qty)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m, qty);
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var orderId = (await service.CreateFromSalesOrderAsync(soId, $"{keyPrefix}-create")).Single();
        await service.ClaimAsync(orderId, $"{keyPrefix}-claim");
        var lineId = (await query.GetOrderAsync(orderId))!.Lines.Single().Id;
        await service.ConfirmPickAsync(orderId, lineId, qty, null, $"{keyPrefix}-pick");
        return (orderId, lineId, soId);
    }

    [Fact]
    public async Task FUL_021_Pack_VerifiesPickedStock_PackageDataRecorded()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId, soId) = await CreatePickedAsync(scope, 5, "pack");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        // Overpacking beyond picked stock fails closed (FUL-020).
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CreatePackageAsync(orderId,
                [new FulfillmentService.PackageLineInput(soLineId, 6m)], "pack-over"));
        Assert.Contains("FUL-020", ex.Message);

        var packageId = await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "pack-ok",
            code: "BOX-1", weightKg: 2.5m, lengthCm: 30m, widthCm: 20m, heightCm: 10m);

        var dto = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.Packed, dto!.Status);

        await using var db = new SupplyForge.Fulfillment.Infrastructure.Data.FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        var package = await db.Packages.Include(p => p.Lines).SingleAsync(p => p.Id == packageId);
        Assert.Equal("BOX-1", package.Code);
        Assert.Equal(2.5m, package.WeightKg);
        Assert.Equal(5m, package.Lines.Single().Qty);
        _ = soId;
    }

    [Fact]
    public async Task FUL_031_Dispatch_ConsumesStock_OutboxAndSalesStatusShipped()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, soId) = await CreatePickedAsync(scope, 5, "disp");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "disp-pack");
        var dispatchId = await service.DispatchAsync(orderId, null, "disp-1");

        var dto = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.Dispatched, dto!.Status);

        await using (var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create()))
        {
            var staging = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.Staging1Id);
            Assert.Equal(0m, staging.OnHand);
            Assert.Equal(0m, staging.Reserved);
            var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == soId);
            Assert.Equal(ReservationStatus.Consumed, reservation.Status);
            Assert.Equal(5m, reservation.ConsumedQty);
            Assert.Equal(1, await inv.StockMovements.CountAsync(
                m => m.MovementType == StockMovement.MovementTypes.Issue && m.SourceDocumentId == dispatchId));
        }

        await using (var integ = new IntegrationsDbContext(_fx.IntegrationsOptions()))
        {
            var message = await integ.OutboxMessages.SingleAsync(m => m.EventType == "ShipmentDispatched");
            using var payload = JsonDocument.Parse(message.PayloadJson);
            Assert.Equal(dispatchId.ToString(), payload.RootElement.GetProperty("DispatchId").GetString());
            Assert.Equal(soId.ToString(), payload.RootElement.GetProperty("SalesOrderId").GetString());
            Assert.Equal(_fx.CustomerId.ToString(), payload.RootElement.GetProperty("CustomerId").GetString());
            Assert.Equal(_fx.BranchId.ToString(), payload.RootElement.GetProperty("BranchId").GetString());
        }

        await using var sales = new SalesDbContext(_fx.SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.SingleAsync(o => o.Id == soId);
        Assert.Equal("Shipped", order.Status);
    }

    [Fact]
    public async Task FUL_032_DispatchPayload_CarriesFrozenLinePrices()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, _) = await CreatePickedAsync(scope, 5, "fin020");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "fin020-pack");
        var dispatchId = await service.DispatchAsync(orderId, null, "fin020-dispatch");

        await using var integ = new IntegrationsDbContext(_fx.IntegrationsOptions());
        var message = await integ.OutboxMessages.SingleAsync(m => m.EventType == "ShipmentDispatched");
        Assert.Equal(1, message.Version);
        using var payload = JsonDocument.Parse(message.PayloadJson);
        Assert.Equal(dispatchId.ToString(), payload.RootElement.GetProperty("DispatchId").GetString());
        Assert.True(payload.RootElement.TryGetProperty("DispatchedAt", out var dispatchedAt));
        Assert.False(string.IsNullOrWhiteSpace(dispatchedAt.GetString()));

        // Seeded frozen SO line: UnitPrice 10, Discount 0, TaxRate 0 (FulfillmentTestFixture).
        var line = payload.RootElement.GetProperty("Lines").EnumerateArray().Single();
        Assert.Equal(soLineId.ToString(), line.GetProperty("SalesOrderLineId").GetString());
        Assert.Equal(5m, line.GetProperty("Qty").GetDecimal());
        Assert.Equal(10m, line.GetProperty("UnitPrice").GetDecimal());
        Assert.Equal(0m, line.GetProperty("Discount").GetDecimal());
        Assert.Equal(0m, line.GetProperty("TaxRate").GetDecimal());
    }

    [Fact]
    public async Task SAL_031_SHP_031_AdvanceToDelivered_LegalOnlyFromShipped()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, soId) = await CreatePickedAsync(scope, 5, "dlv");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;
        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "dlv-pack");
        await service.DispatchAsync(orderId, null, "dlv-1");

        var statusCommand = scope.ServiceProvider.GetRequiredService<ISalesOrderStatusCommand>();
        await statusCommand.AdvanceFulfillmentStatusAsync(soId, SalesOrderStatusCodes.Delivered, "dlv-advance");

        await using var sales = new SalesDbContext(_fx.SalesOptions(), SystemBranchScope.Create());
        Assert.Equal("Delivered", (await sales.SalesOrders.SingleAsync(o => o.Id == soId)).Status);

        // Re-advancing to the current status is an idempotent no-op (SAL-031).
        await statusCommand.AdvanceFulfillmentStatusAsync(soId, SalesOrderStatusCodes.Delivered, "dlv-advance-2");
        Assert.Equal("Delivered", (await sales.SalesOrders.SingleAsync(o => o.Id == soId)).Status);
    }

    [Fact]
    public async Task FUL_033_PartialDispatch_LeavesRemainder_SecondDispatchCompletes()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, soId) = await CreatePickedAsync(scope, 5, "part");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "part-pack");
        await service.DispatchAsync(orderId,
            [new FulfillmentService.DispatchLineInput(soLineId, 2m)], "part-disp-1");

        var afterFirst = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.ReadyForDispatch, afterFirst!.Status);

        await using (var sales1 = new SalesDbContext(_fx.SalesOptions(), SystemBranchScope.Create()))
        {
            Assert.Equal("Partially Shipped",
                (await sales1.SalesOrders.SingleAsync(o => o.Id == soId)).Status);
        }

        await service.DispatchAsync(orderId, null, "part-disp-2");

        var afterSecond = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.Dispatched, afterSecond!.Status);

        await using var sales = new SalesDbContext(_fx.SalesOptions(), SystemBranchScope.Create());
        Assert.Equal("Shipped", (await sales.SalesOrders.SingleAsync(o => o.Id == soId)).Status);
    }

    [Fact]
    public async Task SAL_051_SalesCancel_BlockedAfterPickingStarted_ThenFulfillmentCancelUnblocks()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, soId) = await CreatePickedAsync(scope, 5, "guard");
        var salesService = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => salesService.CancelAsync(soId, "customer changed mind", "sales-cancel-1"));
        Assert.Contains("SAL-051", ex.Message);

        // FUL-040: warehouse cancels fulfillment (goods return, reservations
        // release) — afterwards the Sales cancel proceeds.
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        await service.CancelOrderAsync(orderId, "fulfill-cancel-1");

        await salesService.CancelAsync(soId, "customer changed mind", "sales-cancel-2");

        await using var sales = new SalesDbContext(_fx.SalesOptions(), SystemBranchScope.Create());
        Assert.Equal("Cancelled", (await sales.SalesOrders.SingleAsync(o => o.Id == soId)).Status);

        await using var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create());
        var storage = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.LocationA1Id);
        Assert.Equal(10m, storage.OnHand);
        Assert.Equal(0m, storage.Reserved);
    }

    [Fact]
    public async Task FUL_030_Dispatch_UnknownCarrier_Rejected()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, _) = await CreatePickedAsync(scope, 5, "carrier");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "carrier-pack");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DispatchAsync(orderId, null, "carrier-disp", carrierId: Guid.NewGuid()));
        Assert.Contains("FUL-030", ex.Message);
    }

    [Fact]
    public async Task FUL_IDEM_04_Dispatch_PayloadMismatch_Throws()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, _) = await CreatePickedAsync(scope, 5, "idem-disp");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "idem-disp-pack");

        // First dispatch succeeds
        var dispatchId1 = await service.DispatchAsync(orderId, null, "idem-disp-key", carrierId: _fx.CarrierId);

        // Replay with SAME key but DIFFERENT payload (different carrier) must throw PayloadMismatch
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.DispatchAsync(orderId, null, "idem-disp-key", carrierId: Guid.NewGuid()));
        Assert.Contains("Idempotency payload mismatch on dispatch (IDEM-04)", ex.Message);

        // Verify no duplicate dispatch created
        await using var db = new FulfillmentDbContext(_fx.FulfillmentOptions(), SystemBranchScope.Create());
        Assert.Equal(1, await db.Dispatches.CountAsync(d => d.FulfillmentOrderId == orderId));
    }

    [Fact]
    public async Task FUL_IDEM_04_CreatePackage_PayloadMismatch_Throws()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, _, _) = await CreatePickedAsync(scope, 5, "idem-pack");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var soLineId = (await query.GetOrderAsync(orderId))!.Lines.Single().SalesOrderLineId;

        // First package creation succeeds
        var packageId1 = await service.CreatePackageAsync(orderId,
            [new FulfillmentService.PackageLineInput(soLineId, 5m)], "idem-pack-key");

        // Replay with SAME key but DIFFERENT payload (different weight) must throw PayloadMismatch
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreatePackageAsync(orderId,
                [new FulfillmentService.PackageLineInput(soLineId, 5m)], "idem-pack-key", weightKg: 99m));
        Assert.Contains("Idempotency payload mismatch on package create (IDEM-04)", ex.Message);

        // Verify no duplicate package created
        await using var db = new FulfillmentDbContext(_fx.FulfillmentOptions(), SystemBranchScope.Create());
        Assert.Equal(1, await db.Packages.CountAsync(p => p.FulfillmentOrderId == orderId));
    }
}
