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
using Xunit;

namespace SupplyForge.Inventory.IntegrationTests;

/// <summary>
/// D-14 reservation OFF-mode tests: when <see cref="InventoryReservationOptions.Enabled"/>
/// is false, every reservation operation throws <see cref="ReservationDisabledException"/>
/// and no reservation/backorder rows are created. Legacy posting paths are unchanged.
/// </summary>
public sealed class ReservationDisabledTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ServiceProvider _services = null!;
    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _location1Id;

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
        _dbName = ThrowawayDatabase.NewName("ResvDisabledTest");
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
        await using (var integ = new SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            await integ.Database.MigrateAsync();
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
        // D-14 flag OFF: reservation operations must be inert.
        sc.AddSingleton(Options.Create(new InventoryReservationOptions { Enabled = false }));
        sc.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox>(sp =>
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>());
        sc.AddScoped<StockMovementPoster>();
        sc.AddScoped<IReservationCommand>(sp => sp.GetRequiredService<DisabledReservationCommand>());
        sc.AddScoped<DisabledReservationCommand>();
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
        sc.AddDbContext<SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<InventoryDbContext>(),
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext>()));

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

    [Fact]
    public async Task D14_Off_Reserve_ThrowsReservationDisabledException()
    {
        await SeedStockAsync(10m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        var ex = await Assert.ThrowsAsync<ReservationDisabledException>(() =>
            service.ReserveAsync(new ReserveCommand(
                Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow,
                new[] { new ReservationLineInput(Guid.NewGuid(), _productId, _warehouse1Id, null, 4m) }), "k1"));

        Assert.Contains("D-14 reservation is not approved", ex.Message);

        // No reservation rows created.
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        Assert.Equal(0, await inv.Reservations.CountAsync());
        Assert.Equal(0, await inv.Backorders.CountAsync());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(0m, balance.Reserved);
        Assert.Equal(10m, balance.OnHand);
    }

    [Fact]
    public async Task D14_Off_Release_ThrowsReservationDisabledException()
    {
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        await Assert.ThrowsAsync<ReservationDisabledException>(() =>
            service.ReleaseAsync(Guid.NewGuid(), "k1"));
    }

    [Fact]
    public async Task D14_Off_Consume_ThrowsReservationDisabledException()
    {
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<IReservationCommand>();

        await Assert.ThrowsAsync<ReservationDisabledException>(() =>
            service.ConsumeAsync(Guid.NewGuid(), "k1"));
    }

    [Fact]
    public async Task D14_Off_GoodsReceipt_DoesNotAllocateBackorder()
    {
        // Seed zero on-hand so any allocator run would find nothing to allocate.
        await SeedStockAsync(0m);
        using var scope = CreateSystemScope();
        var poster = scope.ServiceProvider.GetRequiredService<StockMovementPoster>();

        // Post a goods receipt (stock increase). With the flag OFF, the allocator
        // must not run — no wide balance lock, no BackorderAllocator call.
        var movement = new StockMovement
        {
            MovementId = Guid.NewGuid(),
            ProductId = _productId,
            WarehouseId = _warehouse1Id,
            LocationId = _location1Id,
            MovementType = "Receipt",
            Qty = 10m,
            SourceDocumentType = "Test",
            SourceDocumentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            UnitCost = 10.00m
        };
        await poster.PostAsync(movement, "k1", "hash1");

        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var balance = await inv.StockBalances.SingleAsync(b => b.ProductId == _productId);
        Assert.Equal(10m, balance.OnHand);
        Assert.Equal(0m, balance.Reserved);
        Assert.Equal(0, await inv.Backorders.CountAsync());
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid? UserId => Guid.NewGuid();
        public bool IsAuthenticated => true;
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }
}
