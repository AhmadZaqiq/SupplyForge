using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Fulfillment;
using SupplyForge.Fulfillment.Contracts;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// INC3 (FUL-010…014, FUL-040, INV-024): pick confirmation moves stock
/// Storage→Staging and advances pick progress atomically; wrong scans and
/// unclaimed orders fail closed; short picks backorder the remainder;
/// picked returns restore Storage. Requirement IDs in test names (NFR-051).
/// </summary>
public sealed class FulfillmentPickIntegrationTests : IAsyncLifetime
{
    private readonly FulfillmentTestFixture _fx = new();

    public Task InitializeAsync() => _fx.InitializeAsync();

    public Task DisposeAsync() => _fx.DisposeAsync();

    private async Task<(Guid OrderId, Guid LineId)> CreateClaimedAsync(
        IServiceScope scope,
        int qty,
        string keyPrefix)
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, qty)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m, qty);
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var orderId = (await service.CreateFromSalesOrderAsync(soId, $"{keyPrefix}-create")).Single();
        await service.ClaimAsync(orderId, $"{keyPrefix}-claim");

        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var dto = await query.GetOrderAsync(orderId);
        return (orderId, dto!.Lines.Single().Id);
    }

    [Fact]
    public async Task FUL_012_PickConfirm_FullPick_MovesToStaging_StatusPicked()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "full");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        await service.ConfirmPickAsync(orderId, lineId, 5m, null, "pick-full",
            scannedProductId: _fx.Product1Id, scannedLocationId: _fx.LocationA1Id);

        var dto = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.Picked, dto!.Status);
        Assert.Equal(5m, dto.Lines.Single().QtyPicked);

        await using var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create());
        var storage = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.LocationA1Id);
        Assert.Equal(5m, storage.OnHand);
        Assert.Equal(0m, storage.Reserved);
        var staging = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.Staging1Id);
        Assert.Equal(5m, staging.OnHand);
        Assert.Equal(5m, staging.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.PickedQty > 0m);
        Assert.Equal(ReservationStatus.Picked, reservation.Status);
    }

    [Fact]
    public async Task FUL_012_WrongScan_Rejected_NoStockMoved()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "scan");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        var wrongProduct = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmPickAsync(orderId, lineId, 1m, null, "pick-wrong-p",
                scannedProductId: _fx.Product2Id));
        Assert.Contains("FUL-012", wrongProduct.Message);

        var wrongLocation = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmPickAsync(orderId, lineId, 1m, null, "pick-wrong-l",
                scannedLocationId: _fx.LocationB2Id));
        Assert.Contains("FUL-012", wrongLocation.Message);

        await using var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create());
        Assert.Equal(0, await inv.StockMovements.CountAsync());
    }

    [Fact]
    public async Task FUL_010_PickOnUnclaimedOrder_Rejected()
    {
        var soId = await _fx.SeedConfirmedOrderAsync(
            [(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 3m)]);
        await _fx.SeedBalanceAsync(_fx.Product1Id, _fx.Warehouse1Id, _fx.LocationA1Id, 10m, 3m);

        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();
        var orderId = (await service.CreateFromSalesOrderAsync(soId, "unclaimed-create")).Single();
        var lineId = (await query.GetOrderAsync(orderId))!.Lines.Single().Id;

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmPickAsync(orderId, lineId, 3m, null, "pick-unclaimed"));
        Assert.Contains("FUL-010", ex.Message);
    }

    [Fact]
    public async Task FUL_013_ShortPick_BackordersRemainderWithReason()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "short");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        await service.ConfirmPickAsync(orderId, lineId, 2m, "damaged carton", "pick-short");

        var dto = await query.GetOrderAsync(orderId);
        var line = dto!.Lines.Single();
        Assert.Equal(2m, line.QtyPicked);
        Assert.Equal(3m, line.QtyShort);
        Assert.Equal("damaged carton", line.ShortReason);
        Assert.Equal(FulfillmentOrderStatus.Picked, dto.Status);

        await using var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create());
        var backorder = await inv.Backorders.SingleAsync(b => b.Qty == 3m && b.Status == BackorderStatus.Pending || b.Qty == 3m && b.Status == BackorderStatus.Fulfilled);
        Assert.Equal(3m, backorder.Qty);
    }

    [Fact]
    public async Task FUL_012_PartialPick_NoShort_StatusPicking()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "partial");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        await service.ConfirmPickAsync(orderId, lineId, 2m, null, "pick-partial");

        var dto = await query.GetOrderAsync(orderId);
        Assert.Equal(FulfillmentOrderStatus.Picking, dto!.Status);
        Assert.Equal(2m, dto.Lines.Single().QtyPicked);
        Assert.Equal(0m, dto.Lines.Single().QtyShort);
    }

    [Fact]
    public async Task FUL_040_ReturnPicked_RestoresStorage()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "ret");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();
        var query = scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>();

        await service.ConfirmPickAsync(orderId, lineId, 5m, null, "pick-ret");
        await service.ReturnPickedAsync(orderId, lineId, 2m, "return-ret");

        var dto = await query.GetOrderAsync(orderId);
        Assert.Equal(3m, dto!.Lines.Single().QtyPicked);

        await using var inv = new InventoryDbContext(_fx.InventoryOptions(), SystemBranchScope.Create());
        var storage = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.LocationA1Id);
        Assert.Equal(7m, storage.OnHand);
        Assert.Equal(2m, storage.Reserved);
        var staging = await inv.StockBalances.SingleAsync(b => b.LocationId == _fx.Staging1Id);
        Assert.Equal(3m, staging.OnHand);
        Assert.Equal(3m, staging.Reserved);
    }

    [Fact]
    public async Task FUL_IDEM_04_ConfirmPick_PayloadMismatch_Throws()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "idem-pick");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        // First pick confirmation succeeds
        await service.ConfirmPickAsync(orderId, lineId, 3m, null, "idem-pick-key",
            scannedProductId: _fx.Product1Id, scannedLocationId: _fx.LocationA1Id);

        // Replay with SAME key but DIFFERENT payload (different qty) must throw PayloadMismatch
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmPickAsync(orderId, lineId, 4m, null, "idem-pick-key",
                scannedProductId: _fx.Product1Id, scannedLocationId: _fx.LocationA1Id));
        Assert.Contains("Idempotency payload mismatch on pick confirmation (IDEM-04)", ex.Message);

        // Verify pick not duplicated
        var dto = await scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>().GetOrderAsync(orderId);
        Assert.Equal(3m, dto!.Lines.Single().QtyPicked);
    }

    [Fact]
    public async Task FUL_IDEM_04_ReturnPicked_PayloadMismatch_Throws()
    {
        using var scope = _fx.CreateScope(_fx.BranchScope(_fx.BranchId));
        var (orderId, lineId) = await CreateClaimedAsync(scope, 5, "idem-ret");
        var service = scope.ServiceProvider.GetRequiredService<FulfillmentService>();

        // First pick confirmation
        await service.ConfirmPickAsync(orderId, lineId, 5m, null, "pick-for-ret",
            scannedProductId: _fx.Product1Id, scannedLocationId: _fx.LocationA1Id);

        // First return succeeds
        await service.ReturnPickedAsync(orderId, lineId, 2m, "idem-ret-key");

        // Replay with SAME key but DIFFERENT payload (different qty) must throw PayloadMismatch
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ReturnPickedAsync(orderId, lineId, 3m, "idem-ret-key"));
        Assert.Contains("Idempotency payload mismatch on picked return (IDEM-04)", ex.Message);

        // Verify return not duplicated (only 2 returned, not 5)
        var dto = await scope.ServiceProvider.GetRequiredService<IFulfillmentQuery>().GetOrderAsync(orderId);
        Assert.Equal(3m, dto!.Lines.Single().QtyPicked);
    }

    [Fact]
    public async Task PLT_072_FulfillmentOrder_ConcurrentClaim_TranslatesToInvalidOperationException()
    {
        // Seed a Pending fulfillment order directly
        var orderId = Guid.NewGuid();
        await using var seed = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        seed.FulfillmentOrders.Add(new SupplyForge.Fulfillment.FulfillmentOrder
        {
            Id = orderId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = _fx.BranchId,
            WarehouseId = _fx.Warehouse1Id,
            Status = SupplyForge.Fulfillment.FulfillmentOrderStatus.Pending,
            RequestedDelivery = null,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await seed.SaveChangesAsync();

        var throwing = new ConcurrencyThrowingFulfillmentContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create(), throwCount: 1);

        var service = new FulfillmentService(
            throwing,
            new TestCurrentUser(_fx.UserId),
            new SimpleIdempotencyStore(),
            new TestBranchGuard(_fx.BranchScope(_fx.BranchId)),
            new FakeAuditWriter(),
            new FakeSessionFactory(),
            null!, null!, null!, null!);

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            service.ClaimAsync(orderId, "plt-072-ful"));

        Assert.Same(typeof(DbUpdateConcurrencyException), ex.InnerException?.GetType());
        Assert.Contains("concurrency conflict", ex.Message);

        await throwing.DisposeAsync();
    }

    private sealed class SimpleIdempotencyStore : IIdempotencyStore
    {
        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string hash, CancellationToken ct = default) =>
            Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        public Task CompleteAsync(string key, string? snapshot, CancellationToken ct = default) => Task.CompletedTask;
        public Task ReleaseAsync(string key, CancellationToken ct = default) => Task.CompletedTask;
    }

    [Fact]
    public async Task PLT_072_FulfillmentOrder_RealConcurrency_TwoContexts_ThrowsDbUpdateConcurrencyException()
    {
        var orderId = Guid.NewGuid();
        await using var seed = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        seed.FulfillmentOrders.Add(new SupplyForge.Fulfillment.FulfillmentOrder
        {
            Id = orderId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = _fx.BranchId,
            WarehouseId = _fx.Warehouse1Id,
            Status = SupplyForge.Fulfillment.FulfillmentOrderStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await seed.SaveChangesAsync();

        await using var ctxA = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        await using var ctxB = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());

        var orderA = await ctxA.FulfillmentOrders.FirstAsync(o => o.Id == orderId);
        var orderB = await ctxB.FulfillmentOrders.FirstAsync(o => o.Id == orderId);

        orderB.Status = SupplyForge.Fulfillment.FulfillmentOrderStatus.Released;
        orderB.UpdatedAt = DateTimeOffset.UtcNow;
        await ctxB.SaveChangesAsync();

        orderA.Status = SupplyForge.Fulfillment.FulfillmentOrderStatus.Released;
        orderA.UpdatedAt = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxA.SaveChangesAsync());

        await using var verify = new FulfillmentDbContext(
            _fx.FulfillmentOptions(), SystemBranchScope.Create());
        var persisted = await verify.FulfillmentOrders.FirstAsync(o => o.Id == orderId);
        Assert.Equal(SupplyForge.Fulfillment.FulfillmentOrderStatus.Released, persisted.Status);
    }

    private sealed class ConcurrencyThrowingFulfillmentContext : FulfillmentDbContext
    {
        private int _remaining;
        public ConcurrencyThrowingFulfillmentContext(
            DbContextOptions<FulfillmentDbContext> options,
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

    private sealed class TestCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class TestBranchGuard(ICurrentBranchScope scope) : IBranchGuard
    {
        public bool CanAccessAllBranches => scope.IsSystem || scope.IsCompanyWide;
        public void RequireAccess(Guid branchId)
        {
            if (!scope.CanAccess(branchId))
                throw new UnauthorizedAccessException("branch");
        }
        public bool TryRequireAccess(Guid branchId) => scope.CanAccess(branchId);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted { get; private set; }
        public Task CommitAsync(CancellationToken ct = default) { IsCompleted = true; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { IsCompleted = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
