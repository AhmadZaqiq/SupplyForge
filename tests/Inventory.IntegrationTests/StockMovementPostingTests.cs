using System.Data;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;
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
using SupplyForge.Host.Data;
using Xunit;

namespace SupplyForge.Inventory.IntegrationTests;

/// <summary>
/// Integration tests for Inventory module A1-5 Increment 2.
/// Tests run against throwaway SQL Server databases with real EF Core migrations.
/// </summary>
public sealed class StockMovementPostingTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;

    // Test data IDs
    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _warehouse2Id;
    private Guid _warehouse3Id;
    private Guid _location1Id;
    private Guid _location2Id;
    private Guid _location3Id;
    private Guid _branch1Id;
    private Guid _branch2Id;
    private Guid _branch3Id;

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
        _dbName = ThrowawayDatabase.NewName("InvTest");
        await ThrowawayDatabase.CreateAsync(_dbName);

        // Apply migrations for all three modules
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

        // Seed minimal master data: company, branches, product, warehouse, location
        await SeedMasterDataAsync();

        // Build DI container with real implementations (matching Host pattern)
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
        // D-14 flag default OFF in tests; reservation tests set Enabled=true via fixture.
        sc.AddSingleton(Microsoft.Extensions.Options.Options.Create(new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions { Enabled = false }));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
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
            sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<InventoryDbContext>()));

        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task SeedMasterDataAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        await using var pc = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());

        // Create company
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

        // Create three branches
        var branch1 = new Branch { Id = Guid.NewGuid(), Code = "BR1", Name = "Branch 1", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var branch2 = new Branch { Id = Guid.NewGuid(), Code = "BR2", Name = "Branch 2", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var branch3 = new Branch { Id = Guid.NewGuid(), Code = "BR3", Name = "Branch 3", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.AddRange(branch1, branch2, branch3);

        // Create UoM
        var uomId = Guid.NewGuid();
        var uom = new UnitOfMeasure { Id = uomId, Code = "EA", Name = "Each", CreatedAt = DateTimeOffset.UtcNow };
        md.UnitsOfMeasure.Add(uom);

        // Create product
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

        // Create warehouses (one per branch)
        var warehouse1 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-001", Name = "Warehouse 1", BranchId = branch1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var warehouse2 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-002", Name = "Warehouse 2", BranchId = branch2.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var warehouse3 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-003", Name = "Warehouse 3", BranchId = branch3.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.AddRange(warehouse1, warehouse2, warehouse3);

        // Create locations
        var location1 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-001", Name = "Location 1", Type = "Storage", WarehouseId = warehouse1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var location2 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-002", Name = "Location 2", Type = "Storage", WarehouseId = warehouse2.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var location3 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-003", Name = "Location 3", Type = "Storage", WarehouseId = warehouse3.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.AddRange(location1, location2, location3);

        await md.SaveChangesAsync();

        // Store IDs for tests
        _productId = product.Id;
        _warehouse1Id = warehouse1.Id;
        _warehouse2Id = warehouse2.Id;
        _warehouse3Id = warehouse3.Id;
        _location1Id = location1.Id;
        _location2Id = location2.Id;
        _location3Id = location3.Id;
        _branch1Id = branch1.Id;
        _branch2Id = branch2.Id;
        _branch3Id = branch3.Id;
    }

    private StockMovement CreateMovement(Guid productId, Guid warehouseId, Guid locationId, decimal qty, string movementType = "Receipt")
    {
        return new StockMovement
        {
            MovementId = Guid.NewGuid(),
            ProductId = productId,
            WarehouseId = warehouseId,
            LocationId = locationId,
            Qty = qty,
            MovementType = movementType,
            SourceDocumentType = "Test",
            SourceDocumentId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow,
            UnitCost = 10.00m
        };
    }

    /// <summary>
    /// Creates a new scope with system branch scope set, returns the poster and db context.
    /// </summary>
    private (IServiceScope Scope, StockMovementPoster Poster, InventoryDbContext InventoryDb, BranchScopeHolder Holder) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var poster = scope.ServiceProvider.GetRequiredService<StockMovementPoster>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, poster, inventoryDb, holder);
    }

    /// <summary>
    /// Creates a new scope with specific branch scope set, returns the poster and db context.
    /// </summary>
    private async Task<(IServiceScope Scope, StockMovementPoster Poster, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateBranchScopeAsync(Guid branchId)
    {
        var scope = _services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IBranchScopeProvider>();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = await provider.ResolveAsync(branchId);
        var poster = scope.ServiceProvider.GetRequiredService<StockMovementPoster>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, poster, inventoryDb, holder);
    }

    /// <summary>
    /// Creates a new scope with company-wide branch scope set, returns the poster and db context.
    /// </summary>
    private (IServiceScope Scope, StockMovementPoster Poster, InventoryDbContext InventoryDb, BranchScopeHolder Holder) CreateCompanyWideScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = new RequestBranchScope(Array.Empty<Guid>(), isCompanyWide: true);
        var poster = scope.ServiceProvider.GetRequiredService<StockMovementPoster>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, poster, inventoryDb, holder);
    }

    [Fact]
    public async Task INV_010_StockMovement_Immutable_RejectsUpdateAndDelete()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-1", "hash-1");

            // Act & Assert - Update
            movement.Qty = 200;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await inventoryDb.SaveChangesAsync());

            // Act & Assert - Delete
            inventoryDb.StockMovements.Remove(movement);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await inventoryDb.SaveChangesAsync());
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_Update_Rejected_SaveChangesAsyncBool()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-imm-1", "hash-imm-1");

            // Act & Assert - Update via SaveChangesAsync(bool, Ct)
            movement.Qty = 200;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await inventoryDb.SaveChangesAsync(true);
            });
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_Delete_Rejected_SaveChangesAsyncBool()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-imm-2", "hash-imm-2");

            // Act & Assert - Delete via SaveChangesAsync(bool, Ct)
            inventoryDb.StockMovements.Remove(movement);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
            {
                await inventoryDb.SaveChangesAsync(true);
            });
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_Update_Rejected_SaveChangesBool()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-imm-3", "hash-imm-3");

            // Act & Assert - Update via SaveChanges(bool)
            movement.Qty = 200;
            Assert.Throws<InvalidOperationException>(() =>
                inventoryDb.SaveChanges(true));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_Delete_Rejected_SaveChangesBool()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-imm-4", "hash-imm-4");

            // Act & Assert - Delete via SaveChanges(bool)
            inventoryDb.StockMovements.Remove(movement);
            Assert.Throws<InvalidOperationException>(() =>
                inventoryDb.SaveChanges(true));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_011_AtomicPosting_BalanceMatchesMovement()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 50);

            // Act
            await poster.PostAsync(movement, "test-key-2", "hash-2");

            // Assert
            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(50, balance!.OnHand);

            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Single(movements);
            Assert.Equal(50, movements[0].Qty);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task MOD_TXN_01_Rollback_NoPartialWrites()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Act - simulate a failure by posting with invalid data that will cause SaveChanges to fail
            var badMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, -10);

            // Assert - should throw and rollback
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await poster.PostAsync(badMovement, "test-key-3", "hash-3"));

            // Verify no partial writes
            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.Null(balance);

            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Empty(movements);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_NEG_NegativeStock_Rejected()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 50);
            await poster.PostAsync(movement, "test-key-4", "hash-4");

            // Act & Assert - try to remove more than available
            var negativeMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, -100);
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await poster.PostAsync(negativeMovement, "test-key-5", "hash-5"));

            // Verify balance unchanged
            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(50, balance!.OnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_004_Available_CannotIssueBeyondReserved_Rejected()
    {
        // Arrange - INV-004 invariant: available = OnHand - Reserved must stay >= 0.
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Seed an on-hand balance of 100.
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-inv004-1", "hash-inv004-1");

            // Simulate an active reservation: Reserved=60 (available = 40).
            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId
                    && b.WarehouseId == _warehouse1Id
                    && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            balance!.Reserved = 60m;
            await inventoryDb.SaveChangesAsync();

            // Act & Assert - try to issue 50 (more than available = 40).
            var overMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, -50, "Issue");
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await poster.PostAsync(overMovement, "test-key-inv004-2", "hash-inv004-2"));

            // Balance unchanged (OnHand still 100, Reserved still 60).
            var unchanged = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId
                    && b.WarehouseId == _warehouse1Id
                    && b.LocationId == _location1Id);
            Assert.Equal(100m, unchanged!.OnHand);
            Assert.Equal(60m, unchanged.Reserved);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_012_StockMovement_Immutable_EditRejected_Unchanged()
    {
        // Arrange - INV-012: movements never edited/deleted; reversals point to original.
        Guid originalId = Guid.Empty;
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-inv012-1", "hash-inv012-1");

            originalId = movement.MovementId;

            // Act & Assert - editing a posted movement's Qty is rejected.
            movement.Qty = 200;
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await inventoryDb.SaveChangesAsync(true));
        }
        finally
        {
            scope.Dispose();
        }

        // Assert - DB still holds the original Qty (read via fresh context to avoid EF cache).
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            var persisted = await assertInventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.MovementId == originalId);
            Assert.NotNull(persisted);
            Assert.Equal(100m, persisted.Qty);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task DM_7_ConcurrentExistingBalance_NoLostUpdate()
    {
        // Arrange - initial balance
        var (initScope, initPoster, initInventoryDb, _) = CreateSystemScope();
        try
        {
            var initialMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await initPoster.PostAsync(initialMovement, "test-key-6", "hash-6");
        }
        finally
        {
            initScope.Dispose();
        }

        // Act - concurrent updates from multiple tasks
        var tasks = new List<Task>();

        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                var (scope, poster, _, _) = CreateSystemScope();
                try
                {
                    var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 1);
                    await poster.PostAsync(movement, $"concurrent-{Guid.NewGuid()}", $"hash-{Guid.NewGuid()}");
                }
                finally
                {
                    scope.Dispose();
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Assert - all 10 increments should succeed, final balance = 110
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            var balance = await assertInventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(110, balance!.OnHand);

            var movements = await assertInventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Equal(11, movements.Count); // 1 initial + 10 concurrent
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_NEG_ConcurrentNewBalance_AllSucceedViaRetry()
    {
        // Arrange - no initial balance, use system scope
        var tasks = new List<Task>();

        for (int i = 0; i < 10; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                var (scope, poster, _, _) = CreateSystemScope();
                try
                {
                    var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 1);
                    await poster.PostAsync(movement, $"concurrent-new-{Guid.NewGuid()}", $"hash-new-{Guid.NewGuid()}");
                }
                finally
                {
                    scope.Dispose();
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Assert - HOLDLOCK serializes inserts; retry logic handles edge cases.
        // All 10 concurrent inserts succeed sequentially. Final balance = 10 (sum of all movements).
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            var balance = await assertInventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(10, balance!.OnHand); // All 10 succeed with retries

            var movements = await assertInventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Equal(10, movements.Count);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_01_Idempotency_SameKeySamePayload_ReturnsWithoutReplay()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 25);
            string key = "idem-test-1";
            string hash = "idem-hash-1";

            // Act - post twice with same key and payload
            await poster.PostAsync(movement, key, hash);
            await poster.PostAsync(movement, key, hash); // Should not throw, should return early

            // Assert - only one movement recorded
            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Single(movements);

            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(25, balance!.OnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_02_Idempotency_SameKeyDifferentPayload_ThrowsPayloadMismatch()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement1 = CreateMovement(_productId, _warehouse1Id, _location1Id, 25);
            var movement2 = CreateMovement(_productId, _warehouse1Id, _location1Id, 50); // Different qty = different payload
            string key = "idem-test-2";

            // Act
            await poster.PostAsync(movement1, key, "hash-a");

            // Assert - second post with different payload should throw
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await poster.PostAsync(movement2, key, "hash-b"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_03_Idempotency_RetryAfterFailure_Succeeds()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var badMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, -10); // Will fail
            string key = "idem-test-3";
            string hash = "idem-hash-3";

            // Act - first attempt fails validation (negative qty)
            await Assert.ThrowsAsync<InvalidOperationException>(async () =>
                await poster.PostAsync(badMovement, key, hash));

            // ReleaseAsync (called by PostAsync on failure) already deletes the claim row
            // and commits immediately, so no ambient transaction is needed to clear it.
            // Retry with the same key claims a fresh row and proceeds.

            // Retry with valid movement (same key, same payload hash)
            var goodMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, 30);
            await poster.PostAsync(goodMovement, key, hash); // Should succeed now

            // Assert
            var balance = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(30, balance!.OnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_04_Idempotency_ConcurrentSameKey_OneCompletes()
    {
        // Arrange
        var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 10);
        string key = "idem-test-4";
        string hash = "idem-hash-4";

        // Act - concurrent attempts with same key
        var tasks = new List<Task>();
        for (int i = 0; i < 5; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                var (scope, poster, _, _) = CreateSystemScope();
                try
                {
                    await poster.PostAsync(movement, key, hash);
                }
                catch (InvalidOperationException)
                {
                    // Expected for in-progress or already completed
                }
                finally
                {
                    scope.Dispose();
                }
            }));
        }

        await Task.WhenAll(tasks);

        // Assert - only one movement recorded
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            var movements = await assertInventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Single(movements);

            var balance = await assertInventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance);
            Assert.Equal(10, balance!.OnHand);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_05_Idempotency_CompletedKey_ReplayReturnsSilently()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 15);
            string key = "idem-test-5";
            string hash = "idem-hash-5";

            // Act - post and complete
            await poster.PostAsync(movement, key, hash);

            // Simulate a new request with same key (e.g., client retry)
            await poster.PostAsync(movement, key, hash); // Should return without replay

            // Assert - only one movement
            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Single(movements);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_ReplayAfterCompletion_NoDuplicate()
    {
        // Arrange
        var (scope, poster, _, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 25);
            string key = "inv-010-complete-failure-1";
            string hash = "inv-010-hash-1";

            // Act - post once (movement + idempotency claim both committed)
            await poster.PostAsync(movement, key, hash);

            // Assert - exactly one movement after first post
            await using var checkInventoryDb = new InventoryDbContext(
                ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
            var movementsAfterFirst = await checkInventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == movement.SourceDocumentId)
                .ToListAsync();
            Assert.Single(movementsAfterFirst);

            // Assert - idempotency key exists with status "Completed"
            await using var checkPlatformCoreDb = new PlatformCoreDbContext(
                ThrowawayDatabase.PlatformCore(_dbName));
            var idempotencyKey = await checkPlatformCoreDb.IdempotencyKeys
                .FirstOrDefaultAsync(k => k.Key == key);
            Assert.NotNull(idempotencyKey);
            Assert.Equal("Completed", idempotencyKey.Status);

            // Act - post again with same key and movement (client retry / double-post attempt)
            await poster.PostAsync(movement, key, hash);

            // Assert - still only one movement (no double post; CRIT-01 does not reproduce)
            var movementsAfterSecond = await checkInventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == movement.SourceDocumentId)
                .ToListAsync();
            Assert.Single(movementsAfterSecond);
        }
        finally
        {
            scope.Dispose();
        }
    }


    /// <summary>
    /// CRIT-01 / IDEM-05 (A1-11, Phase 2): N parallel posts with DISTINCT
    /// idempotency keys against the same (product, warehouse, location) when
    /// no StockBalance row exists yet. Every post must succeed, every key must
    /// end in status Completed, and replaying every key must add nothing.
    /// This is the retry-path case the completed-key replay test cannot cover:
    /// a retryable insert failure inside PostAsync must never leave the key
    /// un-completed (a later client retry would then claim the key anew and
    /// post a second movement).
    /// </summary>
    [Fact]
    public async Task IDEM_ConcurrentDistinctKeys_AllKeysComplete_ReplayAddsNothing()
    {
        const int posts = 4;
        var keys = Enumerable.Range(0, posts).Select(i => $"idem-concurrent-{Guid.NewGuid():N}-{i}").ToArray();
        var hashes = keys.Select(k => $"hash-{k}").ToArray();

        var tasks = Enumerable.Range(0, posts).Select(i => Task.Run(async () =>
        {
            var (scope, poster, _, _) = CreateSystemScope();
            try
            {
                var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 5);
                await poster.PostAsync(movement, keys[i], hashes[i]);
            }
            finally
            {
                scope.Dispose();
            }
        })).ToArray();

        await Task.WhenAll(tasks);

        await using var inventoryDb = new InventoryDbContext(
            ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());

        // 1) Exactly N movements were posted.
        var movements = await inventoryDb.StockMovements
            .Where(m => m.ProductId == _productId)
            .ToListAsync();
        Assert.Equal(posts, movements.Count);

        // 2) Every key reached Completed — none was silently released by an
        //    internal retry attempt.
        await using var platformDb = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        foreach (var key in keys)
        {
            var row = await platformDb.IdempotencyKeys.FirstOrDefaultAsync(k => k.Key == key);
            Assert.True(row is not null, $"Idempotency key '{key}' is missing after a successful post.");
            Assert.Equal("Completed", row!.Status);
        }

        // 3) Replaying every completed key adds nothing.
        var (replayScope, replayPoster, _, _) = CreateSystemScope();
        try
        {
            for (var i = 0; i < posts; i++)
            {
                var replayMovement = CreateMovement(_productId, _warehouse1Id, _location1Id, 5);
                await replayPoster.PostAsync(replayMovement, keys[i], hashes[i]);
            }
        }
        finally
        {
            replayScope.Dispose();
        }

        var afterReplay = await inventoryDb.StockMovements
            .CountAsync(m => m.ProductId == _productId);
        Assert.Equal(posts, afterReplay);
    }

    [Fact]
    public async Task BRN_012_CrossBranch_Rejected()
    {
        // Arrange - set scope to branch 1
        var (scope, poster, inventoryDb, _) = await CreateBranchScopeAsync(_branch1Id);
        try
        {
            // Act & Assert - try to post to warehouse in branch 2
            var movement = CreateMovement(_productId, _warehouse2Id, _location2Id, 10);
            await Assert.ThrowsAsync<BranchNotFoundException>(async () =>
                await poster.PostAsync(movement, "cross-branch-1", "hash-cross-1"));

            // Verify no movement recorded
            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Empty(movements);

            // Act & Assert - try to post to warehouse in branch 3
            movement = CreateMovement(_productId, _warehouse3Id, _location3Id, 10);
            await Assert.ThrowsAsync<BranchNotFoundException>(async () =>
                await poster.PostAsync(movement, "cross-branch-2", "hash-cross-2"));

            movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Empty(movements);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_CrossBranch_CompanyWide_Allowed()
    {
        // Arrange - set company-wide scope
        var (scope, poster, inventoryDb, _) = CreateCompanyWideScope();
        try
        {
            // Act - should be able to post to any branch's warehouse
            var movement1 = CreateMovement(_productId, _warehouse1Id, _location1Id, 10);
            await poster.PostAsync(movement1, "company-wide-1", "hash-cw-1");

            var movement2 = CreateMovement(_productId, _warehouse2Id, _location2Id, 20);
            await poster.PostAsync(movement2, "company-wide-2", "hash-cw-2");

            var movement3 = CreateMovement(_productId, _warehouse3Id, _location3Id, 30);
            await poster.PostAsync(movement3, "company-wide-3", "hash-cw-3");

            // Assert - all three should succeed
            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Equal(3, movements.Count);

            var balance1 = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
            Assert.NotNull(balance1);
            Assert.Equal(10, balance1!.OnHand);

            var balance2 = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse2Id && b.LocationId == _location2Id);
            Assert.NotNull(balance2);
            Assert.Equal(20, balance2!.OnHand);

            var balance3 = await inventoryDb.StockBalances
                .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse3Id && b.LocationId == _location3Id);
            Assert.NotNull(balance3);
            Assert.Equal(30, balance3!.OnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_CrossBranch_SystemScope_Allowed()
    {
        // Arrange - set system scope
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Act - should be able to post to any branch's warehouse
            var movement1 = CreateMovement(_productId, _warehouse1Id, _location1Id, 10);
            await poster.PostAsync(movement1, "system-1", "hash-sys-1");

            var movement2 = CreateMovement(_productId, _warehouse2Id, _location2Id, 20);
            await poster.PostAsync(movement2, "system-2", "hash-sys-2");

            // Assert - both should succeed
            var movements = await inventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
            Assert.Equal(2, movements.Count);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_CrossBranch_NonExistentWarehouse_Rejected()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var nonExistentWarehouseId = Guid.NewGuid();

            // Act & Assert
            var movement = CreateMovement(_productId, nonExistentWarehouseId, _location1Id, 10);
            await Assert.ThrowsAsync<BranchNotFoundException>(async () =>
                await poster.PostAsync(movement, "non-existent-wh", "hash-ne-wh"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_06_Idempotency_AmbientTransactionRollback_RemovesClaimAndWrites()
    {
        // Arrange: use AmbientDbSessionFactory joining InventoryDbContext + PlatformCoreDbContext
        var (scope, poster, _, _) = CreateSystemScope();
        var sessionFactory = scope.ServiceProvider.GetRequiredService<IDbSessionFactory>();

        // Act: Begin session, post VALID movement (completes inside session), then rollback session
        await using (var session = await sessionFactory.BeginAsync())
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 25);

            await poster.PostAsync(movement, "ambient-idem-1", "ambient-hash-1");

            await session.RollbackAsync(); // Should rollback everything including idempotency claim
        }

        // Assert: Use FRESH contexts to avoid change tracker interference
        await using var checkInventoryDb = new InventoryDbContext(
            ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        await using var checkPlatformCoreDb = new PlatformCoreDbContext(
            ThrowawayDatabase.PlatformCore(_dbName));

        var balance = await checkInventoryDb.StockBalances
            .FirstOrDefaultAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouse1Id && b.LocationId == _location1Id);
        Assert.Null(balance);

        var movements = await checkInventoryDb.StockMovements.Where(m => m.ProductId == _productId).ToListAsync();
        Assert.Empty(movements);

        var idempotencyKey = await checkPlatformCoreDb.IdempotencyKeys
            .FirstOrDefaultAsync(k => k.Key == "ambient-idem-1");
        Assert.Null(idempotencyKey);

        scope.Dispose();
    }

    [Fact]
    public async Task MD_042_LocationDeactivationGuard_WithStock_ReturnsFalse()
    {
        // Arrange - opening balance creates StockBalance with OnHand > 0
        var (initScope, initPoster, initInventoryDb, _) = CreateSystemScope();
        try
        {
            var opening = CreateMovement(_productId, _warehouse1Id, _location1Id, 50, StockMovement.MovementTypes.OpeningBalance);
            opening.UnitCost = 10m;
            await initPoster.PostAsync(opening, "md-042-init", "hash-md-042-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Act - guard checks StockBalance for holdings at location1
        var (scope, _, inventoryDb, _) = CreateSystemScope();
        try
        {
            var guard = scope.ServiceProvider.GetRequiredService<SupplyForge.MasterData.Contracts.Location.ILocationDeactivationGuard>();
            bool canDeactivate = await guard.CanDeactivateAsync(_location1Id);

            // Assert - location with stock cannot be deactivated
            Assert.False(canDeactivate);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task MD_042_LocationDeactivationGuard_WithoutStock_ReturnsTrue()
    {
        // Arrange - location2 has no StockBalance
        var (scope, _, inventoryDb, _) = CreateSystemScope();
        try
        {
            var guard = scope.ServiceProvider.GetRequiredService<SupplyForge.MasterData.Contracts.Location.ILocationDeactivationGuard>();
            bool canDeactivate = await guard.CanDeactivateAsync(_location2Id);

            // Assert - location without stock can be deactivated
            Assert.True(canDeactivate);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_091_ReturnsLocation_Inbound_Rejected()
    {
        // Arrange - create a Returns location
        var returnsLocationId = Guid.NewGuid();
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            md.StorageLocations.Add(new StorageLocation
            {
                Id = returnsLocationId,
                Code = "LOC-RETURNS",
                Name = "Returns Location",
                Type = "Returns",
                WarehouseId = _warehouse1Id,
                IsActive = true,
                IsBlocked = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await md.SaveChangesAsync();
        }

        // Act & Assert - inbound (positive qty) to Returns location rejected
        var (scope, poster, _, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, returnsLocationId, 10m);
            movement.MovementType = StockMovement.MovementTypes.Receipt;

            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-091-inbound", "hash-inv-091-inbound"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_091_ReturnsLocation_Outbound_NotBlockedByInv091()
    {
        // Arrange - create a Returns location and stock there
        var returnsLocationId = Guid.NewGuid();
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Add Returns location via MasterData
            await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
            md.StorageLocations.Add(new StorageLocation
            {
                Id = returnsLocationId,
                Code = "LOC-RETURNS2",
                Name = "Returns Location 2",
                Type = "Returns",
                WarehouseId = _warehouse1Id,
                IsActive = true,
                IsBlocked = false,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await md.SaveChangesAsync();

            // Insert stock at Returns location directly
            inventoryDb.StockBalances.Add(new StockBalance
            {
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = returnsLocationId,
                OnHand = 10m,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await inventoryDb.SaveChangesAsync();

            // Act - outbound (negative qty) from Returns location should NOT be blocked by INV-091
            var movement = CreateMovement(_productId, _warehouse1Id, returnsLocationId, -5m);
            movement.MovementType = StockMovement.MovementTypes.AdjustmentOut;

            // INV-091 only blocks inbound (Qty > 0) to Returns. Outbound should reach
            // WAC checks (different error), proving INV-091 did not block it.
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-091-outbound", "hash-inv-091-outbound"));

            // Assert - error is WAC-related (no ProductCost), not INV-091
            Assert.DoesNotContain("INV-091", ex.Message);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_091_StorageLocation_Inbound_Allowed()
    {
        // Arrange - inbound to Storage location allowed
        var (scope, poster, _, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 10m);
            movement.MovementType = StockMovement.MovementTypes.Receipt;

            await poster.PostAsync(movement, "inv-091-storage-inbound", "hash-inv-091-storage-inbound");

            // Assert - movement posted successfully (no exception)
            Assert.True(true);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_090_ReturnsLocationProvided_NoCustomerReturnWorkflow()
    {
        // INV-090: P1 provides a Returns location but shall not enable the customer-return workflow.
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var returnsLocationId = Guid.NewGuid();
            await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
            md.StorageLocations.Add(new StorageLocation
            {
                Id = returnsLocationId,
                Code = "LOC-RETURNS090",
                Name = "Returns Location 090",
                Type = "Returns",
                WarehouseId = _warehouse1Id,
                IsActive = true,
                IsBlocked = false,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await md.SaveChangesAsync();

            // Returns location is provided and active (retrievable)
            var stored = await md.StorageLocations.SingleAsync(l => l.Id == returnsLocationId);
            Assert.Equal("Returns", stored.Type);
            Assert.True(stored.IsActive);

            // Stock can reside at the Returns location (it is a real, usable location)
            inventoryDb.StockBalances.Add(new StockBalance
            {
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = returnsLocationId,
                OnHand = 10m,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await inventoryDb.SaveChangesAsync();
            var bal = await inventoryDb.StockBalances.SingleAsync(b => b.LocationId == returnsLocationId);
            Assert.Equal(10m, bal.OnHand);

            // No customer-return workflow exists in Inventory (architectural absence — INV-090)
            Assert.DoesNotContain(inventoryDb.Model.GetEntityTypes(),
                e => e.ClrType.Name.Contains("Return", StringComparison.OrdinalIgnoreCase));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_RawSqlUpdate_RejectedByDbTrigger()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-raw-update", "hash-raw-update");

            // Act & Assert - raw SQL UPDATE rejected by INSTEAD OF trigger
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(async () =>
                await inventoryDb.Database.ExecuteSqlInterpolatedAsync(
                    $"UPDATE inventory.StockMovement SET Qty = 200 WHERE MovementId = {movement.MovementId}"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_010_StockMovement_RawSqlDelete_RejectedByDbTrigger()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 100);
            await poster.PostAsync(movement, "test-key-raw-delete", "hash-raw-delete");

            // Act & Assert - raw SQL DELETE rejected by INSTEAD OF trigger
            await Assert.ThrowsAsync<Microsoft.Data.SqlClient.SqlException>(async () =>
                await inventoryDb.Database.ExecuteSqlInterpolatedAsync(
                    $"DELETE FROM inventory.StockMovement WHERE MovementId = {movement.MovementId}"));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_100_UnknownLocation_Rejected_NoPersistence()
    {
        // Arrange - a location id that was never seeded
        var unknownLocationId = Guid.NewGuid();
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, unknownLocationId, 10m);

            // Act & Assert
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-100-unknown", "hash-inv-100-unknown"));
            Assert.Contains("does not exist", ex.Message);

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, unknownLocationId);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_100_InactiveLocation_Rejected_NoPersistence()
    {
        // Arrange - an inactive Storage location in warehouse 1
        var inactiveLocationId = await CreateLocationAsync("Storage", _warehouse1Id, isActive: false, isBlocked: false);
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, inactiveLocationId, 10m);

            // Act & Assert
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-100-inactive", "hash-inv-100-inactive"));
            Assert.Contains("inactive", ex.Message);

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, inactiveLocationId);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_100_BlockedLocation_Rejected_NoPersistence()
    {
        // Arrange - a blocked (but active) Storage location in warehouse 1
        var blockedLocationId = await CreateLocationAsync("Storage", _warehouse1Id, isActive: true, isBlocked: true);
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, blockedLocationId, 10m);

            // Act & Assert
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-100-blocked", "hash-inv-100-blocked"));
            Assert.Contains("blocked", ex.Message);

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, blockedLocationId);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_WrongWarehouseLocation_Rejected_NoPersistence()
    {
        // Arrange - location belongs to warehouse 2, movement targets warehouse 1
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location2Id, 10m);

            // Act & Assert
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "brn-012-wrong-wh", "hash-brn-012-wrong-wh"));
            Assert.Contains("belongs to warehouse", ex.Message);

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, _location2Id);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Theory]
    [InlineData("Receipt", -10)]
    [InlineData("Issue", 10)]
    [InlineData("AdjustmentIn", -10)]
    [InlineData("AdjustmentOut", 10)]
    [InlineData("OpeningBalance", -10)]
    [InlineData("TransferOut", 10)]
    [InlineData("TransferIn", -10)]
    [InlineData("Receipt", 0)]
    public async Task INV_040_InvalidMovementTypeSign_Rejected_NoPersistence(string movementType, decimal qty)
    {
        // Arrange - a valid location so the sign check is what rejects the movement
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, qty, movementType);

            // Act & Assert
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, $"inv-040-{movementType}-{qty}", $"hash-inv-040-{movementType}-{qty}"));

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, _location1Id);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_UnknownMovementType_Rejected_NoPersistence()
    {
        // Arrange
        var (scope, poster, inventoryDb, _) = CreateSystemScope();
        try
        {
            var movement = CreateMovement(_productId, _warehouse1Id, _location1Id, 10m, "BogusType");

            // Act & Assert
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                poster.PostAsync(movement, "inv-040-unknown", "hash-inv-040-unknown"));
            Assert.Contains("Unknown movement type", ex.Message);

            await AssertNoMovementPersistedAsync(inventoryDb, _productId, _warehouse1Id, _location1Id);
        }
        finally
        {
            scope.Dispose();
        }
    }

    private async Task<Guid> CreateLocationAsync(string type, Guid warehouseId, bool isActive, bool isBlocked)
    {
        var id = Guid.NewGuid();
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        md.StorageLocations.Add(new StorageLocation
        {
            Id = id,
            Code = "LOC-" + Guid.NewGuid().ToString("N")[..8],
            Name = "Test Location",
            Type = type,
            WarehouseId = warehouseId,
            IsActive = isActive,
            IsBlocked = isBlocked,
            CreatedAt = DateTimeOffset.UtcNow
        });
        await md.SaveChangesAsync();
        return id;
    }

    private static async Task AssertNoMovementPersistedAsync(
        InventoryDbContext db, Guid productId, Guid warehouseId, Guid locationId)
    {
        var movements = await db.StockMovements.Where(m => m.ProductId == productId).ToListAsync();
        Assert.Empty(movements);

        var balance = await db.StockBalances.FirstOrDefaultAsync(
            b => b.ProductId == productId && b.WarehouseId == warehouseId && b.LocationId == locationId);
        Assert.Null(balance);

        var cost = await db.ProductCosts.FirstOrDefaultAsync(
            pc => pc.ProductId == productId && pc.WarehouseId == warehouseId);
        Assert.Null(cost);
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid? UserId => null;
        public bool IsAuthenticated => false;
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }
}