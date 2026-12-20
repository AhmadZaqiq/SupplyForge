using System.Diagnostics;
using System.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SupplyForge.Host.Integrations;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.MasterData.Infrastructure.Location;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Host.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Jobs;
using SupplyForge.Shared.Notifications;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;
using SupplyForge.Integrations.Infrastructure.Outbox;
using Xunit;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// Integration tests for ReplenishmentWorker (PLT-071, INV-060, INV-061).
/// Tests run against throwaway SQL Server databases with real EF Core migrations.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ReplenishmentWorkerTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;
    private ReplenishmentWorker _worker = null!;
    private CancellationTokenSource _cts = null!;

    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _locationStorageId;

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
        _dbName = ThrowawayDatabase.NewName("InvReplenishWorker");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            await md.Database.MigrateAsync();
        }
        await using (var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            await pc.Database.MigrateAsync();
        }
        await using (var ig = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            await ig.Database.MigrateAsync();
        }
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create()))
        {
            await inv.Database.MigrateAsync();
        }

        await SeedMasterDataAsync();

        var sc = new ServiceCollection();
        RegisterReplenishmentServices(sc, _dbName);
        sc.AddSingleton<ReplenishmentOptions>(new ReplenishmentOptions { PollInterval = TimeSpan.FromMilliseconds(100) });
        _services = sc.BuildServiceProvider();

        var scopeFactory = _services.GetRequiredService<IServiceScopeFactory>();
        var options = _services.GetRequiredService<ReplenishmentOptions>();
        var logger = _services.GetRequiredService<ILogger<ReplenishmentWorker>>();
        _worker = new ReplenishmentWorker(scopeFactory, options, logger);
        _cts = new CancellationTokenSource();
    }

    public async Task DisposeAsync()
    {
        try
        {
            _cts.Cancel();
            await _worker.StopAsync(_cts.Token);
        }
        catch
        {
            // Best effort cleanup.
        }
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task SeedMasterDataAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());

        var company = new Company
        {
            Id = Company.SingletonId,
            LegalName = "Test Company",
            BaseCurrency = "USD",
            Timezone = "UTC",
            DefaultLanguage = "en",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow
        };
        md.Companies.Add(company);

        var branch1 = new Branch { Id = Guid.NewGuid(), Code = "BR1", Name = "Branch 1", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.Add(branch1);

        var uomId = Guid.NewGuid();
        var uom = new UnitOfMeasure { Id = uomId, Code = "EA", Name = "Each", CreatedAt = DateTimeOffset.UtcNow };
        md.UnitsOfMeasure.Add(uom);

        var product = new Product
        {
            Id = Guid.NewGuid(),
            Code = "PROD-001",
            Name = "Test Product",
            Status = "Active",
            BaseUnitOfMeasureId = uomId,
            CategoryId = null,
            CreatedAt = DateTimeOffset.UtcNow
        };
        md.Products.Add(product);

        var warehouse1 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-001", Name = "Warehouse 1", BranchId = branch1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.Add(warehouse1);

        var locationStorage = new StorageLocation
        {
            Id = Guid.NewGuid(),
            Code = "LOC-STORAGE",
            Name = "Storage Location",
            Type = "Storage",
            WarehouseId = warehouse1.Id,
            IsActive = true,
            IsBlocked = false,
            CreatedAt = DateTimeOffset.UtcNow
        };
        md.StorageLocations.Add(locationStorage);

        await md.SaveChangesAsync();

        _productId = product.Id;
        _warehouse1Id = warehouse1.Id;
        _locationStorageId = locationStorage.Id;
    }

    private (IServiceScope Scope, InventoryDbContext InventoryDb) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, inventoryDb);
    }

    private (IServiceScope Scope, IntegrationsDbContext IntegrationsDb) CreateIntegrationsScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var integrationsDb = scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>();
        return (scope, integrationsDb);
    }

    private static void RegisterReplenishmentServices(ServiceCollection sc, string dbName, bool throwingFactory = false)
    {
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
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AvailabilityCalculator>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox,
            SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.ReplenishmentService>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));
        sc.AddDbContext<IntegrationsDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema)));

        if (throwingFactory)
        {
            sc.AddScoped<IDbSessionFactory>(sp =>
            {
                var inner = new AmbientDbSessionFactory(
                    sp.GetRequiredService<PlatformCoreDbContext>(),
                    sp.GetRequiredService<IntegrationsDbContext>(),
                    sp.GetRequiredService<MasterDataDbContext>(),
                    sp.GetRequiredService<InventoryDbContext>());
                return new ThrowingNTimesDbSessionFactory(inner, 2);
            });
        }
        else
        {
            sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
                sp.GetRequiredService<PlatformCoreDbContext>(),
                sp.GetRequiredService<IntegrationsDbContext>(),
                sp.GetRequiredService<MasterDataDbContext>(),
                sp.GetRequiredService<InventoryDbContext>()));
        }
    }

    [Fact]
    public async Task PLT_071_Worker_ExecutesSweep_SetsAlertAndPublishesOutbox()
    {
        // Arrange - stock below reorder point
        var (initScope, initInventoryDb) = CreateSystemScope();
        try
        {
            initInventoryDb.StockBalances.Add(new StockBalance
            {
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _locationStorageId,
                OnHand = 5m,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await initInventoryDb.SaveChangesAsync();

            initInventoryDb.ReorderPoints.Add(new ReorderPoint
            {
                ReorderPointId = Guid.NewGuid(),
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                ReorderPointQty = 20m,
                IsAlerted = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await initInventoryDb.SaveChangesAsync();
        }
        finally
        {
            initScope.Dispose();
        }

        // Act - start worker, wait for sweep
        await _worker.StartAsync(_cts.Token);

        var sw = Stopwatch.StartNew();
        bool alerted = false;
        while (sw.ElapsedMilliseconds < 5000)
        {
            await Task.Delay(50);
            var (checkScope, checkDb) = CreateSystemScope();
            try
            {
                var rp = await checkDb.ReorderPoints
                    .FirstOrDefaultAsync(r => r.ProductId == _productId && r.WarehouseId == _warehouse1Id);
                if (rp is not null && rp.IsAlerted)
                {
                    alerted = true;
                    break;
                }
            }
            finally
            {
                checkScope.Dispose();
            }
        }

        // Assert - sweep ran, alert set, outbox row published
        Assert.True(alerted, "ReplenishmentWorker did not set IsAlerted within timeout.");

        var (assertScope, assertIntegrationsDb) = CreateIntegrationsScope();
        try
        {
            var outboxCount = await assertIntegrationsDb.OutboxMessages
                .CountAsync(x => x.EventType == "StockBelowReorderPoint");
            Assert.True(outboxCount > 0, "No StockBelowReorderPoint outbox row published.");
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task PLT_071_Worker_Failure_DoesNotTerminateLoop()
    {
        // Arrange - stock below reorder point
        var (initScope, initInventoryDb) = CreateSystemScope();
        try
        {
            initInventoryDb.StockBalances.Add(new StockBalance
            {
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _locationStorageId,
                OnHand = 5m,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await initInventoryDb.SaveChangesAsync();

            initInventoryDb.ReorderPoints.Add(new ReorderPoint
            {
                ReorderPointId = Guid.NewGuid(),
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                ReorderPointQty = 20m,
                IsAlerted = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await initInventoryDb.SaveChangesAsync();
        }
        finally
        {
            initScope.Dispose();
        }

        // Build a second provider whose IDbSessionFactory fails the first 2 sweeps.
        ThrowingNTimesDbSessionFactory.ResetCalls();
        var sc2 = new ServiceCollection();
        RegisterReplenishmentServices(sc2, _dbName, throwingFactory: true);
        sc2.AddSingleton<ReplenishmentOptions>(new ReplenishmentOptions { PollInterval = TimeSpan.FromMilliseconds(50) });
        var services2 = sc2.BuildServiceProvider();

        var scopeFactory2 = services2.GetRequiredService<IServiceScopeFactory>();
        var options2 = services2.GetRequiredService<ReplenishmentOptions>();
        var logger2 = services2.GetRequiredService<ILogger<ReplenishmentWorker>>();
        var worker2 = new ReplenishmentWorker(scopeFactory2, options2, logger2);
        var cts2 = new CancellationTokenSource();

        try
        {
            await worker2.StartAsync(cts2.Token);

            // Wait for sweep to succeed after the injected failures.
            var sw = Stopwatch.StartNew();
            bool alerted = false;
            while (sw.ElapsedMilliseconds < 10000)
            {
                await Task.Delay(25);
                using var checkScope = services2.CreateScope();
                var holder = checkScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
                holder.Scope = SystemBranchScope.Create();
                var checkDb = checkScope.ServiceProvider.GetRequiredService<InventoryDbContext>();
                var rp = await checkDb.ReorderPoints
                    .FirstOrDefaultAsync(r => r.ProductId == _productId && r.WarehouseId == _warehouse1Id);
                if (rp is not null && rp.IsAlerted)
                {
                    alerted = true;
                    break;
                }
            }

            Assert.True(alerted, "Worker did not recover from injected failures.");
        }
        finally
        {
            try
            {
                await worker2.StopAsync(cts2.Token);
            }
            catch
            {
                // Best effort cleanup.
            }
            cts2.Cancel();
            services2.Dispose();
        }
    }

    [Fact]
    public async Task PLT_071_Worker_Cancellation_StopsLoop()
    {
        // Arrange - worker starts and runs empty sweeps.

        // Act - start worker, cancel after a few sweeps, verify StopAsync returns.
        await _worker.StartAsync(_cts.Token);
        await Task.Delay(200);

        var stopTask = _worker.StopAsync(_cts.Token);
        var completed = await Task.WhenAny(stopTask, Task.Delay(5000));

        // Assert - loop stopped on cancellation within timeout.
        Assert.Same(stopTask, completed);
    }

    private sealed class ThrowingNTimesDbSessionFactory : IDbSessionFactory
    {
        private readonly IDbSessionFactory _inner;
        private readonly int _throwCount;
        private static int _calls;

        public ThrowingNTimesDbSessionFactory(IDbSessionFactory inner, int throwCount)
        {
            _inner = inner;
            _throwCount = throwCount;
        }

        public static void ResetCalls() => _calls = 0;

        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _calls) <= _throwCount)
            {
                throw new InvalidOperationException("Injected replenishment failure.");
            }
            return _inner.BeginAsync(cancellationToken);
        }
    }
}
