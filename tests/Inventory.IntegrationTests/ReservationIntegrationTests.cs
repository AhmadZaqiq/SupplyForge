using Microsoft.Data.SqlClient;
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
        // Singleton: retry scopes must see the same user so user-scoped
        // idempotency keys stay stable across attempts (D-14 §6).
        sc.AddSingleton<ICurrentUser>(_ => new TestCurrentUser());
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
        // FULFILL-1 (INV-024/026): consume acts on the PICKED quantity in
        // Staging — the old reserve→consume flow now goes reserve→pick→consume.
        await SeedStockAsync(10m);
        var stagingId = await SeedStagingLocationAsync();
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1");

        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            var lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
            await service.PickAsync(new PickReservationCommand(orderId, lineId, stagingId, 4m, 0m), "pick-k");
        }

        await service.ConsumeAsync(orderId, "k2");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.LocationId == _location1Id);
        Assert.Equal(6m, balance.OnHand);
        Assert.Equal(0m, balance.Reserved);
        var stagingBalance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.LocationId == stagingId);
        Assert.Equal(0m, stagingBalance.OnHand);
        Assert.Equal(0m, stagingBalance.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(ReservationStatus.Consumed, reservation.Status);
        Assert.Equal(4m, reservation.ConsumedQty);
        Assert.Equal(0m, reservation.PickedQty);
        Assert.Equal(1, await inv.StockMovements.CountAsync(m => m.MovementType == StockMovement.MovementTypes.Issue && m.SourceDocumentId == orderId));
    }

    private Guid _stagingLocationId;

    private async Task<Guid> SeedStagingLocationAsync()
    {
        if (_stagingLocationId != Guid.Empty)
        {
            return _stagingLocationId;
        }

        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        var staging = new StorageLocation { Id = Guid.NewGuid(), Code = "STG1", Name = "Staging", Type = "Staging", WarehouseId = _warehouse1Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.Add(staging);
        await md.SaveChangesAsync();
        _stagingLocationId = staging.Id;
        return staging.Id;
    }

    [Fact]
    public async Task INV_024_Integration_PickTransition_PickedUnpickedSplit_12_15()
    {
        // D-14 §12.15: reserve 5, pick 3 → Unpicked=2, Picked=3 (Staging),
        // Storage on-hand 2 / Reserved 2, Staging on-hand 3 / Reserved 3.
        await SeedStockAsync(5m);
        var stagingId = await SeedStagingLocationAsync();
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");

        Guid lineId;
        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
        }

        var result = await service.PickAsync(
            new PickReservationCommand(orderId, lineId, stagingId, 3m, 0m), "pick-12-15");
        Assert.Equal(3m, result.QtyPicked);
        Assert.Equal("PartiallyPicked", result.Status);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var storage = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.LocationId == _location1Id);
        Assert.Equal(2m, storage.OnHand);
        Assert.Equal(2m, storage.Reserved);
        var staging = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.LocationId == stagingId);
        Assert.Equal(3m, staging.OnHand);
        Assert.Equal(3m, staging.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(5m, reservation.Qty);
        Assert.Equal(3m, reservation.PickedQty);
        Assert.Equal(2m, reservation.UnpickedQty);
        Assert.Equal(ReservationStatus.PartiallyPicked, reservation.Status);

        var drift = await scope.ServiceProvider.GetRequiredService<ReservationService>().ReconcileReservedAsync();
        Assert.Empty(drift);
    }

    [Fact]
    public async Task INV_024_Integration_ConcurrentPicks_NeverExceedReserved()
    {
        await SeedStockAsync(5m);
        var stagingId = await SeedStagingLocationAsync();
        Guid orderId = Guid.NewGuid();
        Guid lineId;
        using (var scope0 = CreateSystemScope())
        {
            var service0 = scope0.ServiceProvider.GetRequiredService<IReservationCommand>();
            await service0.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");
        }

        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
        }

        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        async Task<bool> TryPickAsync(string key)
        {
            using var scope = CreateSystemScope();
            var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
            await start.Task;
            try
            {
                await service.PickAsync(new PickReservationCommand(orderId, lineId, stagingId, 3m, 0m), key);
                return true;
            }
            catch (InvalidOperationException)
            {
                return false;
            }
        }

        var t1 = Task.Run(() => TryPickAsync("conc-pick-1"));
        var t2 = Task.Run(() => TryPickAsync("conc-pick-2"));
        start.SetResult();
        var outcomes = await Task.WhenAll(t1, t2);

        Assert.Equal(1, outcomes.Count(succeeded => succeeded));

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(3m, reservation.PickedQty);
        Assert.True(reservation.PickedQty <= reservation.Qty);

        using var checkScope = CreateSystemScope();
        var drift = await checkScope.ServiceProvider.GetRequiredService<ReservationService>().ReconcileReservedAsync();
        Assert.Empty(drift);
    }

    [Fact]
    public async Task FUL_013_Integration_ShortPick_RemainderBackorderedAtPriority()
    {
        await SeedStockAsync(10m);
        var stagingId = await SeedStagingLocationAsync();
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");

        Guid lineId;
        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
        }

        var result = await service.PickAsync(
            new PickReservationCommand(orderId, lineId, stagingId, 3m, 2m), "short-pick");
        Assert.Equal(2m, result.QtyBackordered);
        Assert.Equal("Picked", result.Status);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId && r.PickedQty > 0m);
        Assert.Equal(3m, reservation.PickedQty);
        Assert.Equal(2m, reservation.ShortQty);
        var backorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderId);
        Assert.Equal(2m, backorder.Qty);
        Assert.Equal(BackorderStatus.Fulfilled, backorder.Status);
        Assert.Equal(reservation.Priority, backorder.Priority);
        // The allocator immediately re-reserves the freed storage quantity for
        // this same line (stock was physically available), as a new row.
        var reReserved = await inv.Reservations.SingleAsync(
            r => r.SalesOrderId == orderId && r.Status == ReservationStatus.Unpicked);
        Assert.Equal(2m, reReserved.Qty);

        var drift = await scope.ServiceProvider.GetRequiredService<ReservationService>().ReconcileReservedAsync();
        Assert.Empty(drift);
    }

    [Fact]
    public async Task FUL_040_Integration_ReturnPicked_RestoresStorageAndUnpicked()
    {
        await SeedStockAsync(5m);
        var stagingId = await SeedStagingLocationAsync();
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");

        Guid lineId;
        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
        }

        await service.PickAsync(new PickReservationCommand(orderId, lineId, stagingId, 3m, 0m), "pick-ret");
        await service.ReturnPickedAsync(orderId, lineId, 3m, "return-ret");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var storage = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.LocationId == _location1Id);
        Assert.Equal(5m, storage.OnHand);
        Assert.Equal(5m, storage.Reserved);
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(0m, reservation.PickedQty);
        Assert.Equal(ReservationStatus.Unpicked, reservation.Status);

        var drift = await scope.ServiceProvider.GetRequiredService<ReservationService>().ReconcileReservedAsync();
        Assert.Empty(drift);
    }

    [Fact]
    public async Task INV_024_Integration_ReleaseWithPicked_FailsClosed()
    {
        await SeedStockAsync(5m);
        var stagingId = await SeedStagingLocationAsync();
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 5m, DateTimeOffset.UtcNow), "k1");

        Guid lineId;
        await using (var inv0 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            lineId = (await inv0.Reservations.SingleAsync(r => r.SalesOrderId == orderId)).SalesOrderLineId;
        }

        await service.PickAsync(new PickReservationCommand(orderId, lineId, stagingId, 3m, 0m), "pick-rel");

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ReleaseLineAsync(orderId, lineId, "rel-picked"));
        Assert.Contains("FUL-040", ex.Message);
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
    public async Task INV_021_Integration_IdempotentReplay_ReturnsIdenticalResult()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        ReserveCommand command = CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow);

        var first = await service.ReserveAsync(command, "k1");
        var replay = await service.ReserveAsync(command, "k1");

        // Replay must return the same result (ReservedQty, BackorderedQty).
        Assert.Equal(first.Lines.Count, replay.Lines.Count);
        for (int i = 0; i < first.Lines.Count; i++)
        {
            Assert.Equal(first.Lines[i].ReservedQty, replay.Lines[i].ReservedQty);
            Assert.Equal(first.Lines[i].BackorderedQty, replay.Lines[i].BackorderedQty);
            Assert.Equal(first.Lines[i].SalesOrderLineId, replay.Lines[i].SalesOrderLineId);
        }

        // Only one reservation in DB; Reserved unchanged.
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(1, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(4m, balance.Reserved);
    }

    [Fact]
    public async Task INV_021_Integration_IdempotentReplay_PayloadMismatch_Throws()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        ReserveCommand command1 = CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow);
        // Same orderId but different qty = different payload (different hash).
        ReserveCommand command2 = CommandFor(orderId, _productId, _warehouse1Id, 6m, DateTimeOffset.UtcNow);

        await service.ReserveAsync(command1, "k1");

        // Replaying with a different payload must throw.
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ReserveAsync(command2, "k1"));

        // No additional reservation created; Reserved unchanged.
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(1, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(4m, balance.Reserved);
    }

    [Fact]
    public async Task INV_021_Integration_IdempotentReplay_MultiLine_NoDoubleReserve()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        var command = new ReserveCommand(orderId, Guid.NewGuid(), DateTimeOffset.UtcNow,
            new[]
            {
                new ReservationLineInput(Guid.NewGuid(), _productId, _warehouse1Id, null, 3m),
                new ReservationLineInput(Guid.NewGuid(), _productId, _warehouse1Id, null, 3m),
            });

        var first = await service.ReserveAsync(command, "kmulti");
        var replay = await service.ReserveAsync(command, "kmulti");

        // Replay returns same result.
        Assert.Equal(first.Lines.Count, replay.Lines.Count);
        for (int i = 0; i < first.Lines.Count; i++)
        {
            Assert.Equal(first.Lines[i].ReservedQty, replay.Lines[i].ReservedQty);
            Assert.Equal(first.Lines[i].BackorderedQty, replay.Lines[i].BackorderedQty);
        }

        // Only 2 reservations created (one per line), not 4.
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(2, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        // 3 + 3 = 6 reserved (but only 10 available, so 6 reserved total)
        Assert.Equal(6m, balance.Reserved);
    }

    [Fact]
    public async Task INV_021_Integration_FailedReservation_NoPartialChanges()
    {
        // Seed 0 stock (absent balance) — reservation will fully backorder.
        await SeedStockAsync(0m);
        // Remove the balance to simulate absent (SeedStockAsync creates one with 0 on-hand)
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            var balances = await inv.StockBalances.ToListAsync();
            inv.StockBalances.RemoveRange(balances);
            await inv.SaveChangesAsync();
        }

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();

        // This should succeed but fully backorder (0 reserved).
        var result = await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "kfail");

        Assert.Equal(0m, result.Lines[0].ReservedQty);
        Assert.Equal(4m, result.Lines[0].BackorderedQty);

        // No reservation rows created (fully backordered).
        await using var inv2 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(0, await inv2.Reservations.CountAsync(r => r.SalesOrderId == orderId));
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
    public async Task INV_022_Integration_FIFO_OlderWinsDespiteLaterArrival()
    {
        // Brief §12.2 (lock-fairness independence): the NEWER demand arrives
        // and locks first; the OLDER demand (earlier ConfirmedAt/Priority)
        // arrives second. On the receipt, allocation follows Priority — the
        // older backorder is satisfied first regardless of arrival order.
        await SeedStockAsync(0m);
        DateTimeOffset olderConfirmedAt = DateTimeOffset.UtcNow.AddMinutes(-10);
        DateTimeOffset newerConfirmedAt = DateTimeOffset.UtcNow;
        Guid older = Guid.NewGuid();
        Guid newer = Guid.NewGuid();

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        var newerResult = await service.ReserveAsync(CommandFor(newer, _productId, _warehouse1Id, 5m, newerConfirmedAt), "k-newer");
        var olderResult = await service.ReserveAsync(CommandFor(older, _productId, _warehouse1Id, 5m, olderConfirmedAt), "k-older");
        Assert.Equal(5m, newerResult.Lines[0].BackorderedQty);
        Assert.Equal(5m, olderResult.Lines[0].BackorderedQty);

        using var scope2 = CreateSystemScope();
        var poster = scope2.ServiceProvider.GetRequiredService<StockMovementPoster>();
        await PostReceiptAsync(poster, 5m, "rcpt-fairness", "hash-fairness");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var olderBackorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == older);
        Assert.Equal(BackorderStatus.Fulfilled, olderBackorder.Status);
        Assert.Equal(5m, olderBackorder.AllocatedQty);
        var newerBackorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == newer);
        Assert.Equal(BackorderStatus.Pending, newerBackorder.Status);
        Assert.Equal(0m, newerBackorder.AllocatedQty);
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(5m, balance.OnHand);
        Assert.Equal(5m, balance.Reserved);
    }

    [Fact]
    public async Task D14_Integration_OppositeOrderMultiProduct_NoDeadlock()
    {
        // Brief §12.9: (A, B) vs (B, A) line order concurrently — both
        // complete, no deadlock (sorted acquisition), each product reserved
        // exactly once per order.
        await SeedStockAsync(10m);
        Guid productB;
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            var existing = await md.Products.AsNoTracking().SingleAsync(pr => pr.Id == _productId);
            var product2 = new Product
            {
                Id = Guid.NewGuid(),
                Code = "P2",
                Name = "P2",
                Status = "Active",
                BaseUnitOfMeasureId = existing.BaseUnitOfMeasureId,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            md.Products.Add(product2);
            await md.SaveChangesAsync();
            productB = product2.Id;
        }

        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            inv.StockBalances.Add(new StockBalance
            {
                ProductId = productB,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                OnHand = 10m,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            inv.ProductCosts.Add(new ProductCost
            {
                ProductId = productB,
                WarehouseId = _warehouse1Id,
                AvgCost = 10m,
                QtyOnHand = 10m,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await inv.SaveChangesAsync();
        }

        ReserveCommand MultiLine(Guid orderId, params Guid[] products) =>
            new(orderId, Guid.NewGuid(), DateTimeOffset.UtcNow,
                products.Select(pr => new ReservationLineInput(Guid.NewGuid(), pr, _warehouse1Id, null, 4m)).ToArray());

        Guid orderAB = Guid.NewGuid();
        Guid orderBA = Guid.NewGuid();
        using var scopeA = CreateSystemScope();
        using var scopeB = CreateSystemScope();
        var svcA = scopeA.ServiceProvider.GetRequiredService<IReservationCommand>();
        var svcB = scopeB.ServiceProvider.GetRequiredService<IReservationCommand>();

        var taskAB = svcA.ReserveAsync(MultiLine(orderAB, _productId, productB), "k-ab");
        var taskBA = svcB.ReserveAsync(MultiLine(orderBA, productB, _productId), "k-ba");
        ReservationResultDto[] results = await Task.WhenAll(taskAB, taskBA);

        Assert.All(results[0].Lines, l => Assert.Equal(4m, l.ReservedQty));
        Assert.All(results[1].Lines, l => Assert.Equal(4m, l.ReservedQty));

        await using var inv2 = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balances = await inv2.StockBalances.ToListAsync();
        Assert.Equal(2, balances.Count);
        Assert.All(balances, b => Assert.Equal(8m, b.Reserved));
        Assert.Equal(4, await inv2.Reservations.CountAsync(r => r.SalesOrderId == orderAB || r.SalesOrderId == orderBA));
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


    // ---------------------------------------------------------------------
    // D14-ACCEPT-1 deterministic acceptance scenarios (brief §12) + §15
    // defect #3 outbound coverage. Gated synchronization uses SQL
    // lock-manager polling (WaitUntilLockWaitAsync) — no Thread.Sleep, no
    // timing races. Scenario 15 (pick) is Fulfillment/SAL wiring and stays
    // deferred: picking does not exist until SAL-041 is wired (owner
    // decision), so INV-024/§12.15 cannot be exercised yet.
    // ---------------------------------------------------------------------

    private async Task<Guid> SeedSecondLocationAsync(decimal loc1OnHand, decimal loc2OnHand)
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        var location2 = new StorageLocation
        {
            Id = Guid.NewGuid(),
            Code = "L2",
            Name = "L2",
            Type = "Storage",
            WarehouseId = _warehouse1Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.StorageLocations.Add(location2);
        await md.SaveChangesAsync();

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        inv.StockBalances.Add(new StockBalance
        {
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = _location1Id,
            OnHand = loc1OnHand,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        inv.StockBalances.Add(new StockBalance
        {
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = location2.Id,
            OnHand = loc2OnHand,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        inv.ProductCosts.Add(new ProductCost
        {
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            AvgCost = 10m,
            QtyOnHand = loc1OnHand + loc2OnHand,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await inv.SaveChangesAsync();
        return location2.Id;
    }

    private async Task<Guid> SeedSecondWarehouseAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        var warehouse2 = new Warehouse
        {
            Id = Guid.NewGuid(),
            Code = "WH2",
            Name = "W2",
            BranchId = _branch1Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var location = new StorageLocation
        {
            Id = Guid.NewGuid(),
            Code = "L-WH2",
            Name = "L-WH2",
            Type = "Storage",
            WarehouseId = warehouse2.Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Warehouses.Add(warehouse2);
        md.StorageLocations.Add(location);
        await md.SaveChangesAsync();

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        inv.StockBalances.Add(new StockBalance
        {
            ProductId = _productId,
            WarehouseId = warehouse2.Id,
            LocationId = location.Id,
            OnHand = 10m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        inv.ProductCosts.Add(new ProductCost
        {
            ProductId = _productId,
            WarehouseId = warehouse2.Id,
            AvgCost = 10m,
            QtyOnHand = 10m,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await inv.SaveChangesAsync();
        return warehouse2.Id;
    }

    private StockMovementPoster ResolvePosterAsync(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<StockMovementPoster>();

    private StockMovement OutboundMovement(string type, decimal qty, Guid warehouseId, Guid locationId) => new()
    {
        MovementId = Guid.NewGuid(),
        MovementType = type,
        ProductId = _productId,
        WarehouseId = warehouseId,
        LocationId = locationId,
        Qty = qty,
        UnitCost = 0m,
        SourceDocumentType = "Test",
        SourceDocumentId = Guid.NewGuid(),
        CreatedAt = DateTimeOffset.UtcNow,
    };

    [Fact]
    public async Task INV_020_Integration_TransferOutRefusesReservedStock()
    {
        // §12.6 / defect #3: a TransferOut may not consume reserved stock
        // (OnHand 10, Reserved 8 → available 2; TransferOut -5 must refuse).
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        var poster = ResolvePosterAsync(scope);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            poster.PostAsync(OutboundMovement(StockMovement.MovementTypes.TransferOut, -5m, _warehouse1Id, _location1Id), "xfer-out-1", "hash-xfer"));

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(10m, balance.OnHand);
        Assert.Equal(8m, balance.Reserved);
    }

    [Fact]
    public async Task INV_020_Integration_IssueRefusesReservedStock()
    {
        // §12.6 / defect #3: an Issue may not consume reserved stock either.
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k1");

        var poster = ResolvePosterAsync(scope);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            poster.PostAsync(OutboundMovement(StockMovement.MovementTypes.Issue, -5m, _warehouse1Id, _location1Id), "issue-1", "hash-issue"));

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(10m, balance.OnHand);
        Assert.Equal(8m, balance.Reserved);
    }

    [Fact]
    public async Task D14_Integration_Reconcile_DetectsForcedDrift()
    {
        // §12.8 drift leg: corrupt the Reserved cache directly; the
        // reconciliation must surface the drift instead of hiding it.
        // 7 stays within CK_StockBalance_Reserved_Lte_OnHand (OnHand 10)
        // but != the active Σ(Qty) of 4, so it is pure cache drift.
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k1");

        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            await inv.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE inventory.StockBalance SET Reserved = 7 WHERE ProductId = {_productId}");
        }

        using var scope2 = CreateSystemScope();
        var checker = scope2.ServiceProvider.GetRequiredService<ReservationService>();
        var drift = await checker.ReconcileReservedAsync();
        var row = Assert.Single(drift);
        Assert.Equal(_productId, row.ProductId);
        Assert.Equal(7m, row.CachedReserved);
        Assert.Equal(4m, row.ExpectedReserved);
    }

    [Fact]
    public async Task D14_Integration_ReceiptToOtherWarehouse_NotBlockedByLock()
    {
        // §12.2 lock independence: a warehouse-1 balance lock held by an open
        // transaction must not block a receipt into warehouse 2.
        await SeedStockAsync(10m);
        var warehouse2Id = await SeedSecondWarehouseAsync();
        Guid warehouse2LocationId;
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            warehouse2LocationId = await inv.StockBalances
                .Where(b => b.WarehouseId == warehouse2Id)
                .Select(b => b.LocationId)
                .SingleAsync();
        }

        await using var lockConn = new SqlConnection(ThrowawayDatabase.For(_dbName));
        await lockConn.OpenAsync();
        await using var lockTx = await lockConn.BeginTransactionAsync();
        var lockCmd = new SqlCommand(
            "SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = @p AND WarehouseId = @w AND LocationId = @l",
            lockConn, (SqlTransaction)lockTx);
        lockCmd.Parameters.AddWithValue("@p", _productId);
        lockCmd.Parameters.AddWithValue("@w", _warehouse1Id);
        lockCmd.Parameters.AddWithValue("@l", _location1Id);
        await using (var reader = await lockCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) { }
        }

        try
        {
            using var scope = CreateSystemScope();
            var poster = ResolvePosterAsync(scope);
            var receiptTask = poster.PostAsync(new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.Receipt,
                ProductId = _productId,
                WarehouseId = warehouse2Id,
                LocationId = warehouse2LocationId,
                Qty = 3m,
                UnitCost = 10m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            }, "rcpt-wh2", "hash-wh2");

            var completed = await Task.WhenAny(receiptTask, Task.Delay(TimeSpan.FromSeconds(15)));
            Assert.Same(receiptTask, completed);
            await receiptTask;
        }
        finally
        {
            await lockTx.RollbackAsync();
        }
    }

    [Fact]
    public async Task D14_Integration_ConcurrentReceiptsWithBackorder_NoDeadlockFifo()
    {
        // §12.9 opposite-order protocol: two concurrent receipts into the same
        // product+warehouse (wide sorted lock + allocator) serialize without
        // deadlock; the pending backorder is satisfied FIFO exactly once.
        await SeedStockAsync(0m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();
        Guid orderId = Guid.NewGuid();
        await service.ReserveAsync(CommandFor(orderId, _productId, _warehouse1Id, 15m, DateTimeOffset.UtcNow), "k1");

        using var scopeA = CreateSystemScope();
        using var scopeB = CreateSystemScope();
        var posterA = ResolvePosterAsync(scopeA);
        var posterB = ResolvePosterAsync(scopeB);

        var receiptA = OutboundMovement(StockMovement.MovementTypes.Receipt, 10m, _warehouse1Id, _location1Id);
        var receiptB = OutboundMovement(StockMovement.MovementTypes.Receipt, 10m, _warehouse1Id, _location1Id);
        receiptB.UnitCost = 10m;
        receiptA.UnitCost = 10m;

        await Task.WhenAll(
            posterA.PostAsync(receiptA, "rcpt-conc-a", "hash-a"),
            posterB.PostAsync(receiptB, "rcpt-conc-b", "hash-b"));

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(20m, balance.OnHand);
        Assert.Equal(15m, balance.Reserved);
        var backorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderId);
        Assert.Equal(BackorderStatus.Fulfilled, backorder.Status);
        Assert.Equal(15m, backorder.AllocatedQty);
    }

    private async Task WaitUntilLockWaitAsync()
    {
        // Poll the lock manager until some session is WAITING (the reserve
        // task blocked on the gate lock). Bounded: fails the test if the
        // wait never materializes instead of hanging.
        await using var conn = new SqlConnection(ThrowawayDatabase.For(_dbName));
        await conn.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (DateTime.UtcNow < deadline)
        {
            await using var cmd = new SqlCommand(
                "SELECT COUNT(*) FROM sys.dm_tran_locks WHERE request_status = 'WAIT' AND resource_type <> 'DATABASE'",
                conn);
            int waits = (int)(await cmd.ExecuteScalarAsync())!;
            if (waits >= 1)
            {
                return;
            }

            await Task.Delay(25);
        }

        throw new TimeoutException("No lock wait observed within 20s — gate synchronization failed.");
    }

    [Fact]
    public async Task D14_Integration_ReceiptVsReserveRace_NoOverReserve()
    {
        // §12.5: reserve blocks on the gated balance lock; a receipt queues
        // behind the same lock; on release exactly one consistent outcome
        // emerges (no oversell, reconciliation invariant holds).
        await SeedStockAsync(0m);
        Guid orderId = Guid.NewGuid();

        await using var lockConn = new SqlConnection(ThrowawayDatabase.For(_dbName));
        await lockConn.OpenAsync();
        await using var lockTx = await lockConn.BeginTransactionAsync();
        var lockCmd = new SqlCommand(
            "SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = @p AND WarehouseId = @w AND LocationId = @l",
            lockConn, (SqlTransaction)lockTx);
        lockCmd.Parameters.AddWithValue("@p", _productId);
        lockCmd.Parameters.AddWithValue("@w", _warehouse1Id);
        lockCmd.Parameters.AddWithValue("@l", _location1Id);
        await using (var reader = await lockCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync()) { }
        }

        using var reserveScope = CreateSystemScope();
        var reserveService = reserveScope.ServiceProvider.GetRequiredService<IReservationCommand>();
        var reserveTask = reserveService.ReserveAsync(
            CommandFor(orderId, _productId, _warehouse1Id, 8m, DateTimeOffset.UtcNow), "k-race");

        await WaitUntilLockWaitAsync();

        using var receiptScope = CreateSystemScope();
        var poster = ResolvePosterAsync(receiptScope);
        var receiptTask = PostReceiptAsync(poster, 5m, "rcpt-race", "hash-race");
        _ = receiptTask.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);

        await lockTx.CommitAsync();
        await lockConn.CloseAsync();

        var result = await reserveTask;
        await receiptTask;

        Assert.Equal(8m, result.Lines[0].ReservedQty + result.Lines[0].BackorderedQty);
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        var activeStatuses = new[]
        {
            ReservationStatus.Unpicked, ReservationStatus.PartiallyPicked,
            ReservationStatus.Picked, ReservationStatus.PartiallyConsumed,
        };
        decimal activeSum = await inv.Reservations
            .Where(r => activeStatuses.Contains(r.Status))
            .SumAsync(r => r.Qty);
        Assert.Equal(activeSum, balance.Reserved);
        Assert.True(balance.Reserved <= balance.OnHand);
    }

    [Fact]
    public async Task D14_Integration_ForcedDeadlock1205_RetrySucceedsOnce()
    {
        // §12.12: a REAL forced 1205. Gate TXN locks location-2's balance;
        // ReserveAsync (sorted lock protocol) locks location-1 then blocks on
        // location-2; the gate then requests location-1 — a lock cycle SQL
        // Server resolves by victimizing one transaction (1205). The reserve
        // must whole-TXN retry (fresh scope, same idempotency key) and succeed
        // exactly once; gate damage is rolled back either way.
        _ = await SeedSecondLocationAsync(10m, 10m);

        // SQL Server Guid ordering is not .NET Guid.CompareTo ordering, so ask
        // the server which location sorts first; gate on the second so the
        // reserve (sorted protocol) holds the first and blocks on the second,
        // while the gate blocks requesting the first — a guaranteed cycle.
        var orderedLocationIds = new List<Guid>();
        await using (var orderConn = new SqlConnection(ThrowawayDatabase.For(_dbName)))
        {
            await orderConn.OpenAsync();
            var orderCmd = new SqlCommand(
                "SELECT LocationId FROM inventory.StockBalance WHERE ProductId = @p AND WarehouseId = @w ORDER BY ProductId, WarehouseId, LocationId",
                orderConn);
            orderCmd.Parameters.AddWithValue("@p", _productId);
            orderCmd.Parameters.AddWithValue("@w", _warehouse1Id);
            await using var reader = await orderCmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
            {
                orderedLocationIds.Add(reader.GetGuid(0));
            }
        }

        Assert.Equal(2, orderedLocationIds.Count);
        Guid orderId = Guid.NewGuid();

        await using var gateConn = new SqlConnection(ThrowawayDatabase.For(_dbName));
        await gateConn.OpenAsync();
        await using var gateTx = await gateConn.BeginTransactionAsync();

        async Task LockBalanceAsync(Guid locationId)
        {
            var cmd = new SqlCommand(
                "SELECT * FROM inventory.StockBalance WITH (UPDLOCK, ROWLOCK, HOLDLOCK) WHERE ProductId = @p AND WarehouseId = @w AND LocationId = @l",
                gateConn, (SqlTransaction)gateTx);
            cmd.Parameters.AddWithValue("@p", _productId);
            cmd.Parameters.AddWithValue("@w", _warehouse1Id);
            cmd.Parameters.AddWithValue("@l", locationId);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync()) { }
        }

        await LockBalanceAsync(orderedLocationIds[1]);

        using var reserveScope = CreateSystemScope();
        var reserveService = reserveScope.ServiceProvider.GetRequiredService<IReservationCommand>();
        var reserveTask = reserveService.ReserveAsync(
            CommandFor(orderId, _productId, _warehouse1Id, 4m, DateTimeOffset.UtcNow), "k-deadlock");

        await WaitUntilLockWaitAsync();

        try
        {
            await LockBalanceAsync(orderedLocationIds[0]);
            await gateTx.CommitAsync();
        }
        catch (SqlException ex) when (ex.Number == 1205)
        {
            // Gate was the victim: its TXN is already rolled back by SQL Server.
        }
        finally
        {
            await gateConn.CloseAsync();
        }

        var result = await reserveTask;
        Assert.Equal(4m, result.Lines[0].ReservedQty);

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(1, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId && r.Status == ReservationStatus.Unpicked));
        var balances = await inv.StockBalances.Where(b => b.WarehouseId == _warehouse1Id).ToListAsync();
        Assert.Equal(20m, balances.Sum(b => b.OnHand));
        Assert.Equal(4m, balances.Sum(b => b.Reserved));
        Assert.Equal(4m, (await inv.StockBalances.SingleAsync(b => b.LocationId == orderedLocationIds[0])).Reserved);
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