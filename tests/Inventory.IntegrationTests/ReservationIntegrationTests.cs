using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
using SupplyForge.Host.Data;
using SupplyForge.Inventory.Contracts.Reservation;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Inventory.IntegrationTests;

/// <summary>
/// D-14 reservation integration tests (INV-020…026) on real SQL Server throwaway
/// databases. Covers full/partial reservation, absent-balance fail-closed, FIFO
/// priority, release, dispatch consumption, outbound reserved-stock refusal,
/// reconciliation, idempotent replay, concurrent reservation (existing balance),
/// and branch isolation. Requirement IDs are in every test name (NFR-051).
/// </summary>
public sealed class ReservationIntegrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ServiceProvider _services = null!;
    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _location1Id;
    private Guid _branch1Id;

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
        _dbName = ThrowawayDatabase.NewName("ResvTest");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            await md.Database.MigrateAsync();
        }
        await using (var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            await pc.Database.MigrateAsync();
        }
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            await inv.Database.MigrateAsync();
        }

        await SeedAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<IBranchScopeProvider, BranchScopeProvider>();
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Sequencing.IDocumentSequenceService>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Notifications.INotificationStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Jobs.IJobRunStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseBranchResolver>();
        // D-14 flag ON for reservation integration tests (exercises INV-020…026).
        sc.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions { Enabled = true }));
        sc.AddScoped<StockMovementPoster>();
        sc.AddScoped<ReservationService>();
        sc.AddScoped<IReservationCommand>(sp => sp.GetRequiredService<ReservationService>());
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationDeactivationGuard,
            SupplyForge.Inventory.Infrastructure.Location.LocationDeactivationGuard>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<InventoryDbContext>()));

        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task SeedAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        md.Companies.Add(new Company { Id = Company.SingletonId, LegalName = "T", BaseCurrency = "USD", Timezone = "UTC", DefaultLanguage = "en", IsActive = true, CreatedAt = DateTimeOffset.UtcNow });
        var branch = new Branch { Id = Guid.NewGuid(), Code = "BR1", Name = "B1", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.Add(branch);
        var uom = new UnitOfMeasure { Id = Guid.NewGuid(), Code = "EA", Name = "Each", CreatedAt = DateTimeOffset.UtcNow };
        md.UnitsOfMeasure.Add(uom);
        var product = new Product { Id = Guid.NewGuid(), Code = "P1", Name = "P1", Status = "Active", BaseUnitOfMeasureId = uom.Id, CreatedAt = DateTimeOffset.UtcNow };
        md.Products.Add(product);
        var warehouse = new Warehouse { Id = Guid.NewGuid(), Code = "WH1", Name = "W1", BranchId = branch.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.Add(warehouse);
        var location = new StorageLocation { Id = Guid.NewGuid(), Code = "L1", Name = "L1", Type = "Storage", WarehouseId = warehouse.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.Add(location);
        await md.SaveChangesAsync();

        _productId = product.Id;
        _warehouse1Id = warehouse.Id;
        _location1Id = location.Id;
        _branch1Id = branch.Id;
    }

    private async Task SeedStockAsync(decimal onHand)
    {
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        inv.StockBalances.Add(new StockBalance
        {
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = _location1Id,
            OnHand = onHand,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        inv.ProductCosts.Add(new ProductCost
        {
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            AvgCost = 10m,
            QtyOnHand = onHand,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await inv.SaveChangesAsync();
    }

    private IServiceScope CreateSystemScope()
    {
        var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope = SystemBranchScope.Create();
        return scope;
    }

    private static ReserveCommand CommandFor(Guid salesOrderId, Guid product, Guid warehouse, decimal qty, DateTimeOffset priority) =>
        new(salesOrderId, Guid.NewGuid(), priority,
            new[] { new ReservationLineInput(Guid.NewGuid(), product, warehouse, null, qty) });

    [Fact]
    public async Task INV_020_Integration_ReserveFull_NoBackorder()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        var result = await service.ReserveAsync(CommandFor(Guid.NewGuid(), _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1");

        Assert.Equal(4m, result.Lines[0].ReservedQty);
        Assert.Equal(0m, result.Lines[0].BackorderedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(4m, balance.Reserved);
        Assert.Equal(10m, balance.OnHand);
    }

    [Fact]
    public async Task INV_023_Integration_ReservePartial_BackordersRemainder()
    {
        await SeedStockAsync(5m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        var result = await service.ReserveAsync(CommandFor(Guid.NewGuid(), _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        Assert.Equal(5m, result.Lines[0].ReservedQty);
        Assert.Equal(3m, result.Lines[0].BackorderedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(5m, balance.Reserved);
    }

    [Fact]
    public async Task INV_020_Integration_ReserveAbsentBalance_FailsClosed()
    {
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        var result = await service.ReserveAsync(CommandFor(Guid.NewGuid(), _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");

        Assert.Equal(0m, result.Lines[0].ReservedQty);
        Assert.Equal(5m, result.Lines[0].BackorderedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(0, await inv.Reservations.CountAsync());
        Assert.Equal(0, await inv.StockBalances.CountAsync());
    }

    [Fact]
    public async Task INV_025_Integration_Release_FreesReserved()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 6m, DateTimeOffset.UtcNow), "k1");

        await service.ReleaseAsync(orderId, "k2");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(0m, balance.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(ReservationStatus.Released, reservation.Status);
    }

    [Fact]
    public async Task INV_026_Integration_Consume_ReducesOnHandAndReserved()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1");

        await service.ConsumeAsync(orderId, "k2");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(6m, balance.OnHand);
        Assert.Equal(0m, balance.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(ReservationStatus.Consumed, reservation.Status);
        Assert.Equal(1, await inv.StockMovements.CountAsync(m => m.MovementType == StockMovement.MovementTypes.Issue && m.SourceDocumentId == orderId));
    }

    [Fact]
    public async Task INV_020_Integration_OutboundRefusesReservedStock()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        await service.ReserveAsync(CommandFor(Guid.NewGuid(), _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        using var scope2 = CreateSystemScope();
        var poster = scope2.ServiceProvider.GetRequiredService<StockMovementPoster>();
        var movement = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.AdjustmentOut,
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = _location1Id,
            Qty = -5m,
            SourceDocumentType = "Test",
            CreatedAt = DateTimeOffset.UtcNow,
        };

        await Assert.ThrowsAsync<InvalidOperationException>(() => poster.PostAsync(movement, "k-out", "hash"));
    }

    [Fact]
    public async Task D14_Integration_Reconcile_NoDriftAfterMixedOperations()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<ReservationService>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1");

        var drift = await service.ReconcileReservedAsync();

        Assert.Empty(drift);
    }

    [Fact]
    public async Task IDEM_Integration_ReserveReplay_ExactlyOneReservation()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        ReserveCommand command = CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow);

        await service.ReserveAsync(command, "k1");
        await service.ReserveAsync(command, "k1");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(1, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(4m, balance.Reserved);
    }

    [Fact]
    public async Task INV_022_Integration_FIFO_OlderPriorityReservedFirst()
    {
        await SeedStockAsync(5m);
        var older = DateTimeOffset.UtcNow.AddMinutes(-10);
        var newer = DateTimeOffset.UtcNow;

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid olderOrder = Guid.NewGuid();
        Guid newerOrder = Guid.NewGuid();

        // Older demand reserves 5 (all available); newer gets 0 (backordered).
        var olderResult = await service.ReserveAsync(CommandFor(olderOrder, _productId, _warehouse1Id, 5m, older), "k1");
        var newerResult = await service.ReserveAsync(CommandFor(newerOrder, _productId, _warehouse1Id, 5m, newer), "k2");

        Assert.Equal(5m, olderResult.Lines[0].ReservedQty);
        Assert.Equal(0m, newerResult.Lines[0].ReservedQty);
        Assert.Equal(5m, newerResult.Lines[0].BackorderedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var olderRes = await inv.Reservations.SingleAsync(r => r.SalesOrderId == olderOrder);
        Assert.Equal(older, olderRes.Priority);
    }

    [Fact]
    public async Task BRN_Integration_ReserveForeignBranch_Rejected()
    {
        await SeedStockAsync(10m);
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope =
            new RequestBranchScope(new[] { Guid.NewGuid() }, isCompanyWide: false);
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        await Assert.ThrowsAsync<BranchNotFoundException>(
            () => service.ReserveAsync(CommandFor(Guid.NewGuid(), _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1"));
    }

    [Fact]
    public async Task INV_023_Integration_PartialReservation_CreatesBackorder()
    {
        await SeedStockAsync(5m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();

        var result = await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        Assert.Equal(5m, result.Lines[0].ReservedQty);
        Assert.Equal(3m, result.Lines[0].BackorderedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var backorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderId);
        Assert.Equal(3m, backorder.Qty);
        Assert.Equal(0m, backorder.AllocatedQty);
        Assert.Equal(BackorderStatus.Pending, backorder.Status);
    }

    [Fact]
    public async Task D14_Integration_BackorderAllocatedOnReceipt()
    {
        await SeedStockAsync(5m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        // Receipt +5 → onHand 10; the allocator satisfies the backorder (3) FIFO.
        using var scope2 = CreateSystemScope();
        var poster = scope2.ServiceProvider.GetRequiredService<StockMovementPoster>();
        await PostReceiptAsync(poster, 5m, "rcpt1", "hash1");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var backorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderId);
        Assert.Equal(3m, backorder.AllocatedQty);
        Assert.Equal(BackorderStatus.Fulfilled, backorder.Status);
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(10m, balance.OnHand);
        Assert.Equal(8m, balance.Reserved);
        Assert.Equal(2, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
    }

    [Fact]
    public async Task D14_Integration_FIFO_OlderBackorderSatisfiedFirst()
    {
        await SeedStockAsync(5m);
        DateTimeOffset t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset t1 = DateTimeOffset.UtcNow;
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid older = Guid.NewGuid();
        Guid newer = Guid.NewGuid();
        // Older reserves 5 and backorders 3 (qty 8); newer reserves 0 and backorders 5.
        await service.ReserveAsync(CommandFor(older, _productId, _warehouse1Id, 8m, t0), "k1");
        await service.ReserveAsync(CommandFor(newer, _productId, _warehouse1Id, 5m, t1), "k2");

        // Receipt +5 → onHand 10, available 5. Older backorder (3) is satisfied first, newer gets 2.
        using var scope2 = CreateSystemScope();
        var poster = scope2.ServiceProvider.GetRequiredService<StockMovementPoster>();
        await PostReceiptAsync(poster, 5m, "rcpt1", "hash1");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var olderBo = await inv.Backorders.SingleAsync(b => b.SalesOrderId == older);
        var newerBo = await inv.Backorders.SingleAsync(b => b.SalesOrderId == newer);
        Assert.Equal(3m, olderBo.AllocatedQty);
        Assert.Equal(BackorderStatus.Fulfilled, olderBo.Status);
        Assert.Equal(2m, newerBo.AllocatedQty);
        Assert.Equal(BackorderStatus.Pending, newerBo.Status);
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(10m, balance.Reserved);
        Assert.Equal(10m, balance.OnHand);
    }

    [Fact]
    public async Task D14_Integration_ReallocateAfterRelease_OldestOtherPending()
    {
        await SeedStockAsync(5m);
        DateTimeOffset t0 = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset t1 = DateTimeOffset.UtcNow;
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid older = Guid.NewGuid();
        Guid newer = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(older, _productId, _warehouse1Id, 8m, t0), "k1");
        await service.ReserveAsync(CommandFor(newer, _productId, _warehouse1Id, 5m, t1), "k2");

        // Cancel the older order → its 5 released, its own backorder (3) cancelled,
        // and the freed 5 is re-allocated to the oldest OTHER pending demand (newer).
        await service.ReleaseAsync(older, "rel1");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var olderBo = await inv.Backorders.SingleAsync(b => b.SalesOrderId == older);
        Assert.Equal(BackorderStatus.Cancelled, olderBo.Status);
        var newerBo = await inv.Backorders.SingleAsync(b => b.SalesOrderId == newer);
        Assert.Equal(5m, newerBo.AllocatedQty);
        Assert.Equal(BackorderStatus.Fulfilled, newerBo.Status);
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(5m, balance.Reserved);
        var olderRes = await inv.Reservations.SingleAsync(r => r.SalesOrderId == older);
        Assert.Equal(ReservationStatus.Released, olderRes.Status);
    }

    [Fact]
    public async Task D14_Integration_ConcurrentReserve_NoOverReserve()
    {
        await SeedStockAsync(10m);
        Guid a = Guid.NewGuid();
        Guid b = Guid.NewGuid();
        using var scopeA = CreateSystemScope();
        using var scopeB = CreateSystemScope();
        var svcA = scopeA.ServiceProvider.GetRequiredService<IReservationCommand>();
        var svcB = scopeB.ServiceProvider.GetRequiredService<IReservationCommand>();
        DateTimeOffset t = DateTimeOffset.UtcNow;

        var taskA = svcA.ReserveAsync(CommandFor(a, _productId, _warehouse1Id, 6m, t), "ka");
        var taskB = svcB.ReserveAsync(CommandFor(b, _productId, _warehouse1Id, 6m, t), "kb");
        await Task.WhenAll(taskA, taskB);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(x => x.ProductId == _productId);
        Assert.Equal(10m, balance.Reserved);
        Assert.True(balance.Reserved <= balance.OnHand, "Reserved must never exceed OnHand (no over-reserve).");
    }

    [Fact]
    public async Task D14_Integration_Reconcile_NoDriftAfterBackorderAllocation()
    {
        await SeedStockAsync(5m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<ReservationService>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        using var scope2 = CreateSystemScope();
        var poster = scope2.ServiceProvider.GetRequiredService<StockMovementPoster>();
        await PostReceiptAsync(poster, 5m, "rcpt1", "hash1");

        using var scope3 = CreateSystemScope();
        var service3 = scope3.ServiceProvider.GetRequiredService<ReservationService>();
        var drift = await service3.ReconcileReservedAsync();
        Assert.Empty(drift);
    }

    private async Task PostReceiptAsync(StockMovementPoster poster, decimal qty, string key, string hash)
    {
        var receipt = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            MovementType = StockMovement.MovementTypes.Receipt,
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = _location1Id,
            Qty = qty,
            UnitCost = 10m,
            SourceDocumentType = "Test",
            SourceDocumentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
        };
        await poster.PostAsync(receipt, key, hash);
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid? UserId { get; } = Guid.NewGuid();
        public bool IsAuthenticated => true;
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => Guid.NewGuid().ToString();
    }
}