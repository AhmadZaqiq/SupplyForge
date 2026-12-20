using System.Data;
using System.Diagnostics;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Application.Security;
using SupplyForge.PlatformCore.Domain;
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
/// Integration tests for Adjustment orchestration (A1-7, INV-040, INV-042, INV-032).
/// Tests run against throwaway SQL Server databases with real EF Core migrations.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class AdjustmentOrchestrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;

    private Guid _productId;
    private Guid _warehouse1Id;
    private Guid _warehouse2Id;
    private Guid _location1Id;
    private Guid _location2Id;
    private Guid _branch1Id;
    private Guid _branch2Id;

    private int _keyCounter = 0;
    private string NextKey(string prefix) => $"{prefix}-{++_keyCounter}";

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
        _dbName = ThrowawayDatabase.NewName("InvAdj");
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
        await using (var intg = new SupplyForge.Integrations.Infrastructure.Data.IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            await intg.Database.MigrateAsync();
        }

        await SeedMasterDataAsync();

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
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox,
            SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>();
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver>(sp =>
            new TestPermissionResolver(sp.GetRequiredService<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>()));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.TransferOrchestrator>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AdjustmentOrchestrator>();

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
        var branch2 = new Branch { Id = Guid.NewGuid(), Code = "BR2", Name = "Branch 2", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.AddRange(branch1, branch2);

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
        var warehouse2 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-002", Name = "Warehouse 2", BranchId = branch1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.AddRange(warehouse1, warehouse2);

        var location1 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-001", Name = "Location 1", Type = "Storage", WarehouseId = warehouse1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var location2 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-002", Name = "Location 2", Type = "Storage", WarehouseId = warehouse2.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.AddRange(location1, location2);

        await md.SaveChangesAsync();


        _productId = product.Id;
        _warehouse1Id = warehouse1.Id;
        _warehouse2Id = warehouse2.Id;
        _location1Id = location1.Id;
        _location2Id = location2.Id;
        _branch1Id = branch1.Id;
        _branch2Id = branch2.Id;
    }

    private (IServiceScope Scope, AdjustmentOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var orchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    private async Task<(IServiceScope Scope, AdjustmentOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateApproverScopeAsync()
    {
        var sc = new ServiceCollection();
        // Copy registrations from _services but override ICurrentUser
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
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        sc.AddScoped<ICurrentUser>(_ => new TestApproverUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox,
            SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>();
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver>(sp =>
            new TestPermissionResolver(sp.GetRequiredService<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>()));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.TransferOrchestrator>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AdjustmentOrchestrator>();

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

        var services = sc.BuildServiceProvider();
        var scope = services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var orchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    private async Task<(IServiceScope Scope, AdjustmentOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateBranchScopeAsync(Guid branchId)
    {
        var scope = _services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IBranchScopeProvider>();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = await provider.ResolveAsync(branchId);
        var orchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    private static AdjustmentLineInput LineIn(Guid productId, Guid warehouseId, Guid locationId, decimal qty)
    {
        return new AdjustmentLineInput(productId, warehouseId, locationId, qty, StockMovement.MovementTypes.AdjustmentIn);
    }

    private static AdjustmentLineInput LineOut(Guid productId, Guid warehouseId, Guid locationId, decimal qty)
    {
        return new AdjustmentLineInput(productId, warehouseId, locationId, -qty, StockMovement.MovementTypes.AdjustmentOut);
    }

    [Fact]
    public async Task INV_040_Adjustment_PostsMovements()
    {
        // Arrange - opening stock
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 100m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-040-init", "hash-inv-040-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Act - create, approve, post adjustment
        Guid adjustmentId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found 10 units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 10m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Approve with approver scope (perm:approval.approve required)
        var (approveScope, approveOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await approveOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved for testing");
        }
        finally
        {
            approveScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await orchestrator.PostAdjustmentAsync(adjustmentId);

            // Assert - adjustment is Posted
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Posted, adjustment.Status);

            // Assert - AdjustmentIn movement posted
            var movement = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == adjustmentId && m.MovementType == StockMovement.MovementTypes.AdjustmentIn);
            Assert.NotNull(movement);
            Assert.Equal(10m, movement.Qty);
            Assert.Equal(_warehouse1Id, movement.WarehouseId);
            Assert.Equal(_location1Id, movement.LocationId);

            // Assert - stock increased
            var productCost = await inventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse1Id);
            Assert.NotNull(productCost);
            Assert.Equal(110m, productCost.QtyOnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_NeverBelowZero()
    {
        // Arrange - opening stock 10 units
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 10m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-040-neg-init", "hash-inv-040-neg-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Act & Assert - adjustment out of 20 units exceeds stock, rejected by poster
        Guid adjustmentId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "DAMAGED", "Damaged 20 units", _branch1Id,
                new[] { LineOut(_productId, _warehouse1Id, _location1Id, 20m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Approve with approver scope (perm:approval.approve required)
        var (approveScope, approveOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await approveOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved for testing");
        }
        finally
        {
            approveScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.PostAdjustmentAsync(adjustmentId));

            // Assert - adjustment not Posted
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Approved, adjustment.Status);

            // Assert - stock unchanged
            var productCost = await inventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse1Id);
            Assert.NotNull(productCost);
            Assert.Equal(10m, productCost.QtyOnHand);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_StatusTransitions()
    {
        // Arrange - create Draft adjustment
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Approve and reject with approver scope (perm:approval.approve required)
        var (approveScope, approveOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await approveOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved for testing");
            await approveOrchestrator.RejectAdjustmentAsync(adjustmentId, NextKey("reject"), "Rejected for testing");
        }
        finally
        {
            approveScope.Dispose();
        }

        // Assert - Rejected (use fresh scope to avoid cached entity)
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            Adjustment? adjustment = await assertInventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Rejected, adjustment.Status);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_CannotPost_FromDraft()
    {
        // Arrange - Draft adjustment
        var (scope, orchestrator, _, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 200m) },
                NextKey("create"));

            // Act & Assert - cannot post from Draft
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.PostAdjustmentAsync(adjustmentId));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_TransferShortfall_Adjustment_AuditOnly_NoMovements()
    {
        // Arrange - opening stock at source warehouse
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 100m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-032-audit-init", "hash-inv-032-audit-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Create and ship an inter-warehouse transfer, then partially receive
            var transferOrchestrator = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
            Guid transferId = await transferOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve transfer with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveTransferOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveTransferOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally
            {
                approveScope.Dispose();
            }

            await transferOrchestrator.ShipTransferAsync(transferId);
            await transferOrchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 30m);

            // Act - create transfer-shortfall adjustment (audit-only, Posted)
            Guid adjustmentId = await orchestrator.CreateTransferShortfallAdjustmentAsync(
                transferId, "DAMAGED", "Units lost in transit", _branch1Id, NextKey("create-shortfall"));

            // Assert - Posted, SourceDocumentType = Transfer
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Posted, adjustment.Status);
            Assert.Equal("Transfer", adjustment.SourceDocumentType);
            Assert.Equal(transferId, adjustment.SourceDocumentId);

            // Assert - no StockMovements created
            var movements = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == adjustmentId && m.SourceDocumentType == "Adjustment")
                .ToListAsync();
            Assert.Empty(movements);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_SubmitForApproval_DraftToPendingApproval()
    {
        // Arrange - opening stock with WAC > threshold
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 100m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-040-submit-init", "hash-inv-040-submit-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Arrange - Draft adjustment
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 200m) },
                NextKey("create"));

            // Assert - Draft
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Draft, adjustment.Status);

            // Act - Submit for approval
            await orchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));

            // Assert - PendingApproval
            adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.PendingApproval, adjustment.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_Approve_FromPendingApproval()
    {
        // Arrange - opening stock with WAC > threshold
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 100m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-040-approve-init", "hash-inv-040-approve-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Arrange - Draft adjustment
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 200m) },
                NextKey("create"));
            await orchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));

            // Act - Approve from PendingApproval (using different user)
            var (approverScope, approverOrchestrator, _, _) = await CreateApproverScopeAsync();
            try
            {
                await approverOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved for testing");
            }
            finally
            {
                approverScope.Dispose();
            }

            // Assert - Approved (use fresh scope to avoid cached entity)
            var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
            try
            {
                Adjustment? adjustment = await assertInventoryDb.Adjustments.FindAsync([adjustmentId]);
                Assert.NotNull(adjustment);
                Assert.Equal(Adjustment.Statuses.Approved, adjustment.Status);
            }
            finally
            {
                assertScope.Dispose();
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_Reject_FromPendingApproval()
    {
        // Arrange - opening stock with WAC > threshold
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var opening = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = _warehouse1Id,
                LocationId = _location1Id,
                Qty = 100m,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(opening, "inv-040-reject-init", "hash-inv-040-reject-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Arrange - Draft adjustment
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 200m) },
                NextKey("create"));
            await orchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));

            // Act - Reject from PendingApproval (using different user)
            var (approverScope, approverOrchestrator, _, _) = await CreateApproverScopeAsync();
            try
            {
                await approverOrchestrator.RejectAdjustmentAsync(adjustmentId, NextKey("reject"), "Rejected for testing");
            }
            finally
            {
                approverScope.Dispose();
            }

            // Assert - Rejected (use fresh scope to avoid cached entity)
            var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
            try
            {
                Adjustment? adjustment = await assertInventoryDb.Adjustments.FindAsync([adjustmentId]);
                Assert.NotNull(adjustment);
                Assert.Equal(Adjustment.Statuses.Rejected, adjustment.Status);
            }
            finally
            {
                assertScope.Dispose();
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_CannotApprove_FromPosted()
    {
        // Arrange - Posted adjustment
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 200m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Approve with approver scope (perm:approval.approve required)
        var (approveScope, approveOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await approveOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved for testing");
        }
        finally
        {
            approveScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await orchestrator.PostAdjustmentAsync(adjustmentId);
        }
        finally
        {
            scope.Dispose();
        }

        // Assert - cannot approve a Posted adjustment (needs approver scope for permission)
        var (assertScope, assertOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                assertOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Should fail"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_AdjustmentIn_NegativeQty_Rejected()
    {
        // Act & Assert - AdjustmentIn with negative quantity rejected at creation
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CreateAdjustmentAsync(
                    "DAMAGED", "Negative in", _branch1Id,
                    new[] { new AdjustmentLineInput(_productId, _warehouse1Id, _location1Id, -5m, StockMovement.MovementTypes.AdjustmentIn) },
                    NextKey("create")));

            // Assert - no adjustment persisted
            var adjustments = await inventoryDb.Adjustments.ToListAsync();
            Assert.Empty(adjustments);

            // Assert - no adjustment lines persisted
            var lines = await inventoryDb.AdjustmentLines.ToListAsync();
            Assert.Empty(lines);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_AdjustmentOut_PositiveQty_Rejected()
    {
        // Act & Assert - AdjustmentOut with positive quantity rejected at creation
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CreateAdjustmentAsync(
                    "DAMAGED", "Positive out", _branch1Id,
                    new[] { new AdjustmentLineInput(_productId, _warehouse1Id, _location1Id, 5m, StockMovement.MovementTypes.AdjustmentOut) },
                    NextKey("create")));

            // Assert - no adjustment persisted
            var adjustments = await inventoryDb.Adjustments.ToListAsync();
            Assert.Empty(adjustments);

            // Assert - no adjustment lines persisted
            var lines = await inventoryDb.AdjustmentLines.ToListAsync();
            Assert.Empty(lines);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_ZeroQty_Rejected()
    {
        // Act & Assert - zero quantity rejected at creation
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CreateAdjustmentAsync(
                    "DAMAGED", "Zero qty", _branch1Id,
                    new[] { new AdjustmentLineInput(_productId, _warehouse1Id, _location1Id, 0m, StockMovement.MovementTypes.AdjustmentIn) },
                    NextKey("create")));

            // Assert - no adjustment persisted
            var adjustments = await inventoryDb.Adjustments.ToListAsync();
            Assert.Empty(adjustments);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_AdjustmentIn_PositiveQty_Accepted()
    {
        // Act - AdjustmentIn with positive quantity accepted
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "FOUND", "Positive in", _branch1Id,
                new[] { new AdjustmentLineInput(_productId, _warehouse1Id, _location1Id, 5m, StockMovement.MovementTypes.AdjustmentIn) },
                NextKey("create"));

            // Assert - adjustment persisted
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Draft, adjustment.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_AdjustmentOut_NegativeQty_Accepted()
    {
        // Act - AdjustmentOut with negative quantity accepted
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid adjustmentId = await orchestrator.CreateAdjustmentAsync(
                "DAMAGED", "Negative out", _branch1Id,
                new[] { new AdjustmentLineInput(_productId, _warehouse1Id, _location1Id, -5m, StockMovement.MovementTypes.AdjustmentOut) },
                NextKey("create"));

            // Assert - adjustment persisted
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Draft, adjustment.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_Approve_WrongBranch_Rejected()
    {
        // Arrange - adjustment created in branch1
        Guid adjustmentId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to approve from branch2 scope
        (IServiceScope branch2Scope, AdjustmentOrchestrator branch2Orchestrator, InventoryDbContext _, BranchScopeHolder _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Should fail"));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_Reject_WrongBranch_Rejected()
    {
        // Arrange - adjustment created in branch1
        Guid adjustmentId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to reject from branch2 scope
        (IServiceScope branch2Scope, AdjustmentOrchestrator branch2Orchestrator, InventoryDbContext _, BranchScopeHolder _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.RejectAdjustmentAsync(adjustmentId, NextKey("reject"), "Should fail"));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_040_Adjustment_Post_WrongBranch_Rejected()
    {
        // Arrange - adjustment created and approved in branch1
        Guid adjustmentId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Approve with approver scope (perm:approval.approve required)
        var (approveScope, approveOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await approveOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Approved");
        }
        finally
        {
            approveScope.Dispose();
        }

        // Act & Assert - try to post from branch2 scope
        (IServiceScope branch2Scope, AdjustmentOrchestrator branch2Orchestrator, InventoryDbContext _, BranchScopeHolder _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.PostAdjustmentAsync(adjustmentId));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Adjustment_PLt032_CannotApproveOwn()
    {
        // Arrange - User A (1111...) creates an adjustment
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // User B (2222..., approver) submits for approval
        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A (creator, has perm:approval.approve via system scope) cannot approve their own adjustment (PLT-032)
        // System scope user is 1111..., and FakePermissionResolver/TestPermissionResolver grants approve to all in system scope
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.ApproveAdjustmentAsync(adjustmentId, NextKey("approve"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Adjustment_PLt032_CannotRejectOwn()
    {
        // Arrange - User A creates, User B submits
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A cannot reject their own adjustment (PLT-032)
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.RejectAdjustmentAsync(adjustmentId, NextKey("reject"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Adjustment_PLt032_CannotReturnOwn()
    {
        // Arrange - User A creates, User B submits
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units", _branch1Id,
                new[] { LineIn(_productId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A cannot return their own adjustment for change (PLT-032)
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.ReturnForChangeAsync(adjustmentId, NextKey("return"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Adjustment_MissingCost_RequiresApproval()
    {
        // Arrange - create a product WITHOUT ProductCost (fail-closed scenario)
        Guid noCostProductId;
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            var uom = await md.UnitsOfMeasure.FirstAsync();
            var product = new Product
            {
                Id = Guid.NewGuid(),
                Code = "PROD-NOCOST",
                Name = "No Cost Product",
                Status = "Active",
                BaseUnitOfMeasureId = uom.Id,
                CategoryId = null,
                CreatedAt = DateTimeOffset.UtcNow
            };
            md.Products.Add(product);
            await md.SaveChangesAsync();
            noCostProductId = product.Id;
        }

        // User A creates adjustment with the no-cost product
        Guid adjustmentId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            adjustmentId = await createOrchestrator.CreateAdjustmentAsync(
                "FOUND", "Found units no cost", _branch1Id,
                new[] { LineIn(noCostProductId, _warehouse1Id, _location1Id, 5m) },
                NextKey("create"));
        }
        finally
        {
            createScope.Dispose();
        }

        // Act - submit for approval (no ProductCost → fail-closed → PendingApproval)
        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(adjustmentId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Assert - adjustment is PendingApproval, not auto-approved
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            Adjustment? adjustment = await assertInventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.PendingApproval, adjustment.Status);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        private static readonly Guid FixedUserId = Guid.Parse("11111111-1111-1111-1111-111111111111");

        public Guid? UserId => FixedUserId;
        public bool IsAuthenticated => true;
    }

    private sealed class TestApproverUser : ICurrentUser
    {
        private static readonly Guid ApproverUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");

        public Guid? UserId => ApproverUserId;
        public bool IsAuthenticated => true;
    }

    private sealed class TestPermissionResolver : IPermissionResolver
    {
        private readonly IPermissionResolver _inner;
        private static readonly Guid ApproverUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly HashSet<string> ApproverPermissions = new(StringComparer.OrdinalIgnoreCase)
        {
            "perm:approval.approve",
            "perm:approval.reject",
            "perm:approval.return-for-change"
        };

        public TestPermissionResolver(IPermissionResolver inner) => _inner = inner;

        public Task<bool> HasPermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default)
        {
            if (userId == ApproverUserId && ApproverPermissions.Contains(permissionCode))
            {
                return Task.FromResult(true);
            }
            return _inner.HasPermissionAsync(userId, permissionCode, cancellationToken);
        }
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-integration";
    }
}
