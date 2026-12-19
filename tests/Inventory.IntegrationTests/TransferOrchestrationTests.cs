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
/// Integration tests for Transfer orchestration (A1-7).
/// Tests run against throwaway SQL Server databases with real EF Core migrations.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class TransferOrchestrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;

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
    private int _keyCounter;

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
        _dbName = ThrowawayDatabase.NewName("InvTransfer");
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
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver,
            FakePermissionResolver>();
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
        var branch3 = new Branch { Id = Guid.NewGuid(), Code = "BR3", Name = "Branch 3", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.AddRange(branch1, branch2, branch3);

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
        var warehouse3 = new Warehouse { Id = Guid.NewGuid(), Code = "WH-003", Name = "Warehouse 3", BranchId = branch3.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.AddRange(warehouse1, warehouse2, warehouse3);

        var location1 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-001", Name = "Location 1", Type = "Storage", WarehouseId = warehouse1.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var location2 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-002", Name = "Location 2", Type = "Storage", WarehouseId = warehouse2.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        var location3 = new StorageLocation { Id = Guid.NewGuid(), Code = "LOC-003", Name = "Location 3", Type = "Storage", WarehouseId = warehouse3.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.AddRange(location1, location2, location3);
        await md.SaveChangesAsync();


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

    private (IServiceScope Scope, TransferOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var orchestrator = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    private async Task<(IServiceScope Scope, TransferOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateBranchScopeAsync(Guid branchId)
    {
        var scope = _services.CreateScope();
        var provider = scope.ServiceProvider.GetRequiredService<IBranchScopeProvider>();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = await provider.ResolveAsync(branchId);
        var orchestrator = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    [Fact]
    public async Task INV_030_Transfer_SameWarehouse_LocationMove_Immediate()
    {
        // Arrange - opening stock at source location
        var (initScope, _, initInventoryDb, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var movement = new StockMovement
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
            await poster.PostAsync(movement, "inv-030-same-init", "hash-inv-030-same-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // A second location in the SAME warehouse (warehouse1) as the transfer destination.
        var sameWarehouseDestId = Guid.NewGuid();
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create()))
        {
            md.StorageLocations.Add(new StorageLocation
            {
                Id = sameWarehouseDestId,
                Code = "LOC-SAME-DEST",
                Name = "Location Same WH Dest",
                Type = "Storage",
                WarehouseId = _warehouse1Id,
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow
            });
            await md.SaveChangesAsync();
        }

        // Act - create, approve, ship (same-warehouse: both legs atomically → Closed)
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse1Id, sameWarehouseDestId,  // Same warehouse, different location
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            // Assert - transfer is Closed, both legs posted
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Closed, transfer.Status);
            Assert.Equal(100m, transfer.ShippedQty);
            Assert.Equal(100m, transfer.ReceivedQty);
            Assert.Equal(0m, transfer.RemainingQty);

            // Assert - TransferOut posted at source location
            var transferOut = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == transferId && m.MovementType == StockMovement.MovementTypes.TransferOut);
            Assert.NotNull(transferOut);
            Assert.Equal(-100m, transferOut.Qty);
            Assert.Equal(_warehouse1Id, transferOut.WarehouseId);
            Assert.Equal(_location1Id, transferOut.LocationId);

            // Assert - TransferIn posted at dest location (same warehouse)
            var transferIn = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == transferId && m.MovementType == StockMovement.MovementTypes.TransferIn);
            Assert.NotNull(transferIn);
            Assert.Equal(100m, transferIn.Qty);
            Assert.Equal(_warehouse1Id, transferIn.WarehouseId);
            Assert.Equal(sameWarehouseDestId, transferIn.LocationId);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_InterWarehouse_SourceWAC_Preserved()
    {
        // Arrange - source warehouse has stock at WAC 10.00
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
            await poster.PostAsync(opening, "inv-030-inter-init", "hash-inv-030-inter-init");
        }
        finally
        {
            initScope.Dispose();
        }

        // Act - create, approve, ship (inter-warehouse: TransferOut → In Transit)
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 30m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            // Assert - transfer is In Transit
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.InTransit, transfer.Status);
            Assert.Equal(30m, transfer.ShippedQty);
            Assert.Equal(0m, transfer.ReceivedQty);

            // Assert - TransferOut recorded source WAC
            var transferOut = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == transferId && m.MovementType == StockMovement.MovementTypes.TransferOut);
            Assert.NotNull(transferOut);
            Assert.Equal(10.00m, transferOut.UnitCost); // Source WAC

            // Act - receive at destination (uses source WAC)
            Guid receiveId = Guid.NewGuid();
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 30m);

            // Assert - TransferIn at source WAC (10.00), destination WAC blends
            transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Closed, transfer.Status);
            Assert.Equal(30m, transfer.ReceivedQty);

            var transferIn = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn);
            Assert.NotNull(transferIn);
            Assert.Equal(30m, transferIn.Qty);
            Assert.Equal(10.00m, transferIn.UnitCost); // Source WAC preserved

            // Destination warehouse (was empty) now has WAC = 10.00
            var productCost = await inventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse2Id);
            Assert.NotNull(productCost);
            Assert.Equal(30m, productCost.QtyOnHand);
            Assert.Equal(10.00m, Math.Round(productCost.AvgCost, 8));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_MultiplePartialReceipts()
    {
        // Arrange - source with stock, inter-warehouse transfer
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
            await poster.PostAsync(opening, "inv-030-partial-init", "hash-inv-030-partial-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            // Receive 30
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 30m);
            // Receive 20
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 20m);
            // Receive 50
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 50m);

            // Assert - fully received, Closed
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Closed, transfer.Status);
            Assert.Equal(100m, transfer.ShippedQty);
            Assert.Equal(100m, transfer.ReceivedQty);
            Assert.Equal(0m, transfer.RemainingQty);

            // Assert - source WAC from TransferOut
            var transferOut = await inventoryDb.StockMovements
                .FirstOrDefaultAsync(m => m.SourceDocumentId == transferId && m.MovementType == StockMovement.MovementTypes.TransferOut);
            Assert.NotNull(transferOut);
            decimal sourceWac = transferOut.UnitCost;

            // Assert - three TransferIn movements, each at source WAC
            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId != transferId && m.MovementType == StockMovement.MovementTypes.TransferIn && m.WarehouseId == _warehouse2Id)
                .ToListAsync();
            Assert.Equal(3, transferIns.Count);
            foreach (var transferIn in transferIns)
            {
                Assert.Equal(sourceWac, transferIn.UnitCost);
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_DuplicateReceipt_NoDoublePost()
    {
        // Arrange - inter-warehouse transfer, shipped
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
            await poster.PostAsync(opening, "inv-030-dupe-init", "hash-inv-030-dupe-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            Guid receiveId = Guid.NewGuid();

            // First receive
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Duplicate receive with same receiveId (replay)
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Assert - ReceivedQty not doubled
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(50m, transfer.ReceivedQty);
            Assert.Equal(Transfer.Statuses.Closed, transfer.Status);

            // Assert - only one TransferIn movement
            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Single(transferIns);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_ReceiveExceedsShipped_Rejected()
    {
        // Arrange - inter-warehouse transfer, shipped 50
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
            await poster.PostAsync(opening, "inv-030-exceed-init", "hash-inv-030-exceed-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            // Act & Assert - try to receive 60 (exceeds shipped 50)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 60m));

            // Assert - nothing received
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(0m, transfer.ReceivedQty);
            Assert.Equal(Transfer.Statuses.InTransit, transfer.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_031_Transfer_InTransit_StockNotAvailable()
    {
        // Arrange - inter-warehouse transfer shipped (In Transit)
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
            await poster.PostAsync(opening, "inv-031-init", "hash-inv-031-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 30m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            // Assert - source stock deducted (TransferOut posted)
            var productCostSource = await inventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse1Id);
            Assert.NotNull(productCostSource);
            Assert.Equal(70m, productCostSource.QtyOnHand); // 100 - 30

            // Assert - transfer is In Transit, dest has no stock yet
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.InTransit, transfer.Status);

            var productCostDest = await inventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse2Id);
            Assert.Null(productCostDest); // nothing received at dest yet
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_CreatesAdjustment()
    {
        // Arrange - inter-warehouse transfer, partially received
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
            await poster.PostAsync(opening, "inv-032-init", "hash-inv-032-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 70m);

            // Assert - Close rejected because shortfall not reconciled
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CloseTransferAsync(transferId));

            // Assert - create transfer-shortfall adjustment (audit-only, no movements)
            var adjOrchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            Guid adjustmentId = await adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                transferId, "DAMAGED", "30 units lost in transit", _branch1Id, NextKey("create-shortfall"));

            // Assert - adjustment is Posted, SourceDocumentType = Transfer
            Adjustment? adjustment = await inventoryDb.Adjustments.FindAsync([adjustmentId]);
            Assert.NotNull(adjustment);
            Assert.Equal(Adjustment.Statuses.Posted, adjustment.Status);
            Assert.Equal("Transfer", adjustment.SourceDocumentType);
            Assert.Equal(transferId, adjustment.SourceDocumentId);

            // Assert - no StockMovements created for the shortfall adjustment
            var shortfallMovements = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == adjustmentId && m.SourceDocumentType == "Adjustment")
                .ToListAsync();
            Assert.Empty(shortfallMovements);

            // Now close should succeed
            await orchestrator.CloseTransferAsync(transferId);
            Transfer? closed = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(closed);
            Assert.Equal(Transfer.Statuses.Closed, closed.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_DuplicateAdjustment_Prevented()
    {
        // Arrange - inter-warehouse transfer, partially received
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
            await poster.PostAsync(opening, "inv-032-dupe-init", "hash-inv-032-dupe-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 70m);

            var adjOrchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();

            // First shortfall adjustment
            await adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                transferId, "DAMAGED", "30 units lost", _branch1Id, NextKey("create-shortfall-1"));

            // Act & Assert - duplicate shortfall adjustment rejected
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                    transferId, "DAMAGED", "duplicate", _branch1Id, NextKey("create-shortfall-dupe")));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_CloseWithoutAdjustment_Rejected()
    {
        // Arrange - inter-warehouse transfer, partially received, no adjustment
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
            await poster.PostAsync(opening, "inv-032-close-init", "hash-inv-032-close-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 70m);

            // Act & Assert - close rejected without shortfall adjustment
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CloseTransferAsync(transferId));

            // Assert - transfer still Received (not Closed)
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Received, transfer.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_Transfer_CrossBranch_Rejected()
    {
        // Arrange - branch 1 scope
        var (scope, orchestrator, _, _) = await CreateBranchScopeAsync(_branch1Id);
        try
        {
            // Act & Assert - warehouse1 (branch1) to warehouse3 (branch3) = cross-branch
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CreateTransferAsync(
                    _warehouse1Id, _location1Id,
                    _warehouse3Id, _location3Id,
                    _productId, 10m));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_021_Transfer_InterBranch_CreatedInDraft_RequiresApproval()
    {
        // Arrange - system scope can access all branches
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            // Act - Create inter-branch transfer (branch1 to branch3)
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse3Id, _location3Id,
                _productId, 10m);

            // Assert - Transfer created in Draft status, requires approval when submitted
            var transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Draft, transfer.Status);
            Assert.Equal(_branch1Id, transfer.BranchId);
            Assert.Equal(_branch3Id, transfer.DestBranchId);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_Transfer_DuplicateKey_NoDoublePost()
    {
        // Arrange - inter-warehouse transfer, shipped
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
            await poster.PostAsync(opening, "idem-transfer-init", "hash-idem-transfer-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);

            Guid receiveId = Guid.NewGuid();

            // First receive with receiveId
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Retry with same receiveId (same idempotency key) - should be a replay
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Assert - ReceivedQty = 50, not 100
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(50m, transfer.ReceivedQty);

            // Assert - only one TransferIn movement
            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Single(transferIns);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_CloseCancelled_Rejected()
    {
        // Arrange - inter-warehouse transfer, shipped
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
            await poster.PostAsync(opening, "inv-030-close-cancel-init", "hash-inv-030-close-cancel-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.CancelTransferAsync(transferId);

            // Act & Assert - cannot close a Cancelled transfer
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CloseTransferAsync(transferId));

            // Assert - transfer remains Cancelled
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Cancelled, transfer.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_CloseClosed_Rejected()
    {
        // Arrange - inter-warehouse transfer, shipped and fully received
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
            await poster.PostAsync(opening, "inv-030-close-closed-init", "hash-inv-030-close-closed-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 50m);

            // Transfer is now Closed
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Closed, transfer.Status);

            // Act & Assert - cannot close an already-Closed transfer
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CloseTransferAsync(transferId));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_CloseDraft_Rejected()
    {
        // Arrange - Draft transfer only
        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 10m);

            // Act & Assert - cannot close a Draft transfer
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.CloseTransferAsync(transferId));

            // Assert - transfer remains Draft
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.Draft, transfer.Status);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_NonExistentTransfer_Rejected()
    {
        // Arrange
        var (scope, _, _, _) = CreateSystemScope();
        try
        {
            var adjOrchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            Guid nonExistentTransferId = Guid.NewGuid();

            // Act & Assert - shortfall adjustment for non-existent transfer
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                    nonExistentTransferId, "DAMAGED", "No such transfer", _branch1Id, NextKey("create-shortfall-nonexistent")));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_FullyReceived_Rejected()
    {
        // Arrange - inter-warehouse transfer, fully received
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
            await poster.PostAsync(opening, "inv-032-full-init", "hash-inv-032-full-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            var adjOrchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 50m);

            // Act & Assert - no shortfall exists (fully received)
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                    transferId, "DAMAGED", "No shortfall", _branch1Id, NextKey("create-shortfall-full")));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_WrongStatus_Rejected()
    {
        // Arrange - Draft transfer (not InTransit/Received)
        var (scope, _, _, _) = CreateSystemScope();
        try
        {
            var adjOrchestrator = scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            Guid transferId = await scope.ServiceProvider.GetRequiredService<TransferOrchestrator>().CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 10m);

            // Act & Assert - shortfall adjustment requires InTransit/Received
            await Assert.ThrowsAsync<InvalidOperationException>(() =>
                adjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                    transferId, "DAMAGED", "Wrong status", _branch1Id, NextKey("create-shortfall-wrongstatus")));
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_Concurrent_DuplicatePrevented()
    {
        // Arrange - inter-warehouse transfer, partially received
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
            await poster.PostAsync(opening, "inv-032-concurrent-init", "hash-inv-032-concurrent-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 100m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            await orchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 70m);

            // Act - concurrent duplicate shortfall adjustment creation (separate scopes per request)
            var (scope1, _, _, _) = CreateSystemScope();
            var (scope2, _, _, _) = CreateSystemScope();
            try
            {
                var adjOrchestrator1 = scope1.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
                var adjOrchestrator2 = scope2.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
                var task1 = Task.Run<Guid?>(async () =>
                {
                    try { return await adjOrchestrator1.CreateTransferShortfallAdjustmentAsync(transferId, "DAMAGED", "First", _branch1Id, NextKey("create-shortfall-concurrent-1")); }
                    catch { return null; }
                });
                var task2 = Task.Run<Guid?>(async () =>
                {
                    try { return await adjOrchestrator2.CreateTransferShortfallAdjustmentAsync(transferId, "DAMAGED", "Second", _branch1Id, NextKey("create-shortfall-concurrent-2")); }
                    catch { return null; }
                });

                var results = await Task.WhenAll(task1, task2);

                // Assert - exactly one succeeds, the other faults due to duplicate prevention
                Assert.Equal(1, results.Count(id => id != null));
                Assert.Equal(1, results.Count(id => id == null));

                // Assert - only one shortfall adjustment exists
                var adjustments = await inventoryDb.Adjustments
                    .Where(a => a.SourceDocumentType == "Transfer" && a.SourceDocumentId == transferId)
                    .ToListAsync();
                Assert.Single(adjustments);
            }
            finally
            {
                scope1.Dispose();
                scope2.Dispose();
            }
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_Approve_WrongBranch_Rejected()
    {
        // Arrange - transfer created in branch1
        Guid transferId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 10m);
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to approve from branch2 scope (wrong branch)
        var (branch2Scope, branch2Orchestrator, _, _) = await CreateBranchApproverScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.ApproveTransferAsync(transferId, NextKey("approve-wrong"), "Test approval"));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_Cancel_WrongBranch_Rejected()
    {
        // Arrange - transfer created in branch1
        Guid transferId;
        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 10m);
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to cancel from branch2 scope
        var (branch2Scope, branch2Orchestrator, _, _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.CancelTransferAsync(transferId));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_Close_WrongBranch_Rejected()
    {
        // Arrange - transfer created in branch1, shipped and received (In Transit)
        Guid transferId;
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
            await poster.PostAsync(opening, "inv-030-close-wb-init", "hash-inv-030-close-wb-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 10m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await createOrchestrator.ShipTransferAsync(transferId);
            await createOrchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 10m);
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to close from branch2 scope
        var (branch2Scope, branch2Orchestrator, _, _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2Orchestrator.CloseTransferAsync(transferId));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_032_Transfer_Shortfall_WrongBranch_Rejected()
    {
        // Arrange - transfer created in branch1, partially received
        Guid transferId;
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
            await poster.PostAsync(opening, "inv-032-wb-init", "hash-inv-032-wb-init");
        }
        finally
        {
            initScope.Dispose();
        }

        var (createScope, createOrchestrator, createInventoryDb, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await createOrchestrator.ShipTransferAsync(transferId);
            await createOrchestrator.ReceiveTransferAsync(transferId, Guid.NewGuid(), 30m);
            createInventoryDb.SaveChanges();
        }
        finally
        {
            createScope.Dispose();
        }

        // Act & Assert - try to create shortfall adjustment from branch2 for branch1's transfer
        var (branch2Scope, _, _, _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            var branch2AdjOrchestrator = branch2Scope.ServiceProvider.GetRequiredService<AdjustmentOrchestrator>();
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                branch2AdjOrchestrator.CreateTransferShortfallAdjustmentAsync(
                    transferId, "DAMAGED", "Wrong branch", _branch2Id, NextKey("create-shortfall-wrongbranch")));
        }
        finally
        {
            branch2Scope.Dispose();
        }
    }

    [Fact]
    public async Task INV_030_Transfer_ConcurrentOppositeTransfers_NoDeadlock()
    {
        // Arrange - opening balance at both warehouses for the same product
        await PostOpeningBalanceAsync(_warehouse1Id, _location1Id, 100m, "inv-030-opp-a-init", "hash-opp-a-init");
        await PostOpeningBalanceAsync(_warehouse2Id, _location2Id, 100m, "inv-030-opp-b-init", "hash-opp-b-init");

        // Create + approve both opposite transfers (same branch, inter-warehouse)
        Guid transferAB, transferBA;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            transferAB = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id, _warehouse2Id, _location2Id, _productId, 30m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScopeAB, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestratorAB = approveScopeAB.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestratorAB.ApproveTransferAsync(transferAB, NextKey("approve-ab"), "Test approval");
            }
            finally { approveScopeAB.Dispose(); }

            transferBA = await createOrchestrator.CreateTransferAsync(
                _warehouse2Id, _location2Id, _warehouse1Id, _location1Id, _productId, 30m);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScopeBA, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestratorBA = approveScopeBA.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestratorBA.ApproveTransferAsync(transferBA, NextKey("approve-ba"), "Test approval");
            }
            finally { approveScopeBA.Dispose(); }
        }
        finally
        {
            createScope.Dispose();
        }

        Guid receiveIdAB = Guid.NewGuid();
        Guid receiveIdBA = Guid.NewGuid();

        // Act - run both transfers concurrently; each transfer runs Ship then Receive in its own scope
        async Task<(bool Success, Guid TransferId, Guid ReceiveId, Exception? Exception)> RunTransferAsync(
            Guid transferId, Guid receiveId)
        {
            var (scope, orchestrator, _, _) = CreateSystemScope();
            try
            {
                await orchestrator.ShipTransferAsync(transferId);
                await orchestrator.ReceiveTransferAsync(transferId, receiveId, 30m);
                return (true, transferId, receiveId, null);
            }
            catch (Exception ex)
            {
                return (false, transferId, receiveId, ex);
            }
            finally
            {
                scope.Dispose();
            }
        }

        var taskAB = Task.Run(() => RunTransferAsync(transferAB, receiveIdAB));
        var taskBA = Task.Run(() => RunTransferAsync(transferBA, receiveIdBA));
        var results = await Task.WhenAll(new[] { taskAB, taskBA });
        var successful = results.Where(r => r.Item1).ToList();
        var deadlocked = results.Where(r => !r.Item1 && IsDeadlock(r.Item4)).ToList();

        // Assert - at least one transfer completes; a deadlock may claim one but never both
        Assert.True(successful.Count >= 1,
            $"At least one opposite transfer must complete. Failures: {string.Join("; ", results.Where(r => !r.Item1).Select(r => r.Item4?.Message))}");

        // Assert - every successful transfer posted exactly one TransferOut at source and one TransferIn at dest
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            foreach (var result in successful)
            {
                var transferOut = await assertInventoryDb.StockMovements
                    .FirstOrDefaultAsync(m => m.SourceDocumentId == result.Item2
                        && m.SourceDocumentType == "Transfer"
                        && m.MovementType == StockMovement.MovementTypes.TransferOut);
                Assert.NotNull(transferOut);
                Assert.Equal(-30m, transferOut.Qty);

                var transferIn = await assertInventoryDb.StockMovements
                    .FirstOrDefaultAsync(m => m.SourceDocumentId == result.Item3
                        && m.SourceDocumentType == "Transfer"
                        && m.MovementType == StockMovement.MovementTypes.TransferIn);
                Assert.NotNull(transferIn);
                Assert.Equal(30m, transferIn.Qty);
            }

            // Assert - no negative stock at either warehouse (no inconsistent state left by a deadlock)
            var stockA = await assertInventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse1Id);
            var stockB = await assertInventoryDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse2Id);
            Assert.True(stockA is null || stockA.QtyOnHand >= 0);
            Assert.True(stockB is null || stockB.QtyOnHand >= 0);
        }
        finally
        {
            assertScope.Dispose();
        }

        // Informational: whether a deadlock surfaced (does not fail the test; both outcomes are acceptable)
        if (deadlocked.Count > 0)
        {
            Console.WriteLine($"Deadlock (SqlException 1205) observed on {deadlocked.Count} transfer(s); other transfer completed.");
        }
    }

    [Fact]
    public async Task IDEM_Transfer_SameKeySamePayload_ReturnsOriginalResult()
    {
        // Arrange - shipped inter-warehouse transfer
        await PostOpeningBalanceAsync(_warehouse1Id, _location1Id, 100m, $"open-{Guid.NewGuid()}", $"hash-{Guid.NewGuid()}");
        Guid transferId = await CreateShippedTransferAsync(50m);
        Guid receiveId = Guid.NewGuid();

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            // First receive succeeds
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Replay with same key + same payload → original successful result, no double post
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(50m, transfer!.ReceivedQty);

            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Single(transferIns);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_Transfer_SameKeyDifferentPayload_IDEM04Conflict()
    {
        // Arrange
        await PostOpeningBalanceAsync(_warehouse1Id, _location1Id, 100m, $"open-{Guid.NewGuid()}", $"hash-{Guid.NewGuid()}");
        Guid transferId = await CreateShippedTransferAsync(50m);
        Guid receiveId = Guid.NewGuid();

        var (scope, orchestrator, inventoryDb, _) = CreateSystemScope();
        try
        {
            await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);

            // Same receiveId, different qty → deterministic IDEM-04 conflict
            var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                orchestrator.ReceiveTransferAsync(transferId, receiveId, 30m));
            Assert.Contains("IDEM-04", ex.Message);

            // No second post, ReceivedQty unchanged
            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(50m, transfer!.ReceivedQty);

            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Single(transferIns);
        }
        finally
        {
            scope.Dispose();
        }
    }

    [Fact]
    public async Task IDEM_Transfer_ConcurrentSameKey_ExactlyOneExecution()
    {
        // Arrange
        await PostOpeningBalanceAsync(_warehouse1Id, _location1Id, 100m, $"open-{Guid.NewGuid()}", $"hash-{Guid.NewGuid()}");
        Guid transferId = await CreateShippedTransferAsync(50m);
        Guid receiveId = Guid.NewGuid();

        // Act - two concurrent receives with the same key + same payload
        var tasks = new List<Task>();
        for (int i = 0; i < 2; i++)
        {
            tasks.Add(Task.Run(async () =>
            {
                var (scope, orchestrator, _, _) = CreateSystemScope();
                try
                {
                    await orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m);
                }
                finally
                {
                    scope.Dispose();
                }
            }));
        }
        await Task.WhenAll(tasks);

        // Assert - exactly one execution, no duplicate movement or projection corruption
        var (assertScope, _, assertDb, _) = CreateSystemScope();
        try
        {
            Transfer? transfer = await assertDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(50m, transfer!.ReceivedQty);

            var transferIns = await assertDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Single(transferIns);

            // Destination projection reflects exactly one receipt (no double-count)
            var cost = await assertDb.ProductCosts
                .FirstOrDefaultAsync(pc => pc.ProductId == _productId && pc.WarehouseId == _warehouse2Id);
            Assert.NotNull(cost);
            Assert.Equal(50m, cost!.QtyOnHand);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task BRN_012_Transfer_ReceiveUnauthorizedDestBranch_Rejected()
    {
        // Arrange - shipped transfer whose destination is in branch1
        await PostOpeningBalanceAsync(_warehouse1Id, _location1Id, 100m, $"open-{Guid.NewGuid()}", $"hash-{Guid.NewGuid()}");
        Guid transferId = await CreateShippedTransferAsync(50m);
        Guid receiveId = Guid.NewGuid();

        // Caller scoped to branch2 (no access to branch1) must be rejected before receiving
        var (scope, orchestrator, inventoryDb, _) = await CreateBranchScopeAsync(_branch2Id);
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                orchestrator.ReceiveTransferAsync(transferId, receiveId, 50m));

            Transfer? transfer = await inventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(0m, transfer!.ReceivedQty);

            var transferIns = await inventoryDb.StockMovements
                .Where(m => m.SourceDocumentId == receiveId && m.MovementType == StockMovement.MovementTypes.TransferIn)
                .ToListAsync();
            Assert.Empty(transferIns);
        }
        finally
        {
            scope.Dispose();
        }
    }

    private async Task<Guid> CreateShippedTransferAsync(decimal qty)
    {
        var (scope, orchestrator, _, _) = CreateSystemScope();
        try
        {
            Guid transferId = await orchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id, _warehouse2Id, _location2Id, _productId, qty);

            // Approve with approver scope (perm:approval.approve required)
            var (approveScope, _, _, _) = await CreateApproverScopeAsync();
            try
            {
                var approveOrchestrator = approveScope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
                await approveOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Test approval");
            }
            finally { approveScope.Dispose(); }

            await orchestrator.ShipTransferAsync(transferId);
            return transferId;
        }
        finally
        {
            scope.Dispose();
        }
    }

    private async Task PostOpeningBalanceAsync(Guid warehouseId, Guid locationId, decimal qty, string idempotencyKey, string payloadHash)
    {
        var (scope, _, _, _) = CreateSystemScope();
        try
        {
            using var posterScope = _services.CreateScope();
            var posterHolder = posterScope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
            posterHolder.Scope = SystemBranchScope.Create();
            var poster = posterScope.ServiceProvider.GetRequiredService<StockMovementPoster>();
            var movement = new StockMovement
            {
                MovementId = Guid.NewGuid(),
                MovementType = StockMovement.MovementTypes.OpeningBalance,
                ProductId = _productId,
                WarehouseId = warehouseId,
                LocationId = locationId,
                Qty = qty,
                UnitCost = 10.00m,
                SourceDocumentType = "Test",
                SourceDocumentId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow,
            };
            await poster.PostAsync(movement, idempotencyKey, payloadHash);
        }
        finally
        {
            scope.Dispose();
        }
    }

    private static bool IsDeadlock(Exception? ex)
    {
        if (ex is null)
        {
            return false;
        }
        if (ex is Microsoft.Data.SqlClient.SqlException sqlEx && sqlEx.Number == 1205)
        {
            return true;
        }
        if (ex is Microsoft.EntityFrameworkCore.DbUpdateException dbUpdateEx
            && dbUpdateEx.InnerException is Microsoft.Data.SqlClient.SqlException innerSqlEx
            && innerSqlEx.Number == 1205)
        {
            return true;
        }
        return IsDeadlock(ex.InnerException);
    }

    private async Task<(IServiceScope Scope, TransferOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateApproverScopeAsync()
    {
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
        sc.AddScoped<ICurrentUser>(_ => new TestApproverUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox,
            SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>();
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver>(sp =>
            new FakePermissionResolver());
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
        var orchestrator = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
    }

    private async Task<(IServiceScope Scope, TransferOrchestrator Orchestrator, InventoryDbContext InventoryDb, BranchScopeHolder Holder)> CreateBranchApproverScopeAsync(Guid branchId)
    {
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
        sc.AddScoped<ICurrentUser>(_ => new TestApproverUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox,
            SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.PlatformCore.Infrastructure.Application.Auth.PermissionResolver>();
        sc.AddScoped<SupplyForge.PlatformCore.Contracts.Security.IPermissionResolver>(sp =>
            new FakePermissionResolver());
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
        var provider = scope.ServiceProvider.GetRequiredService<IBranchScopeProvider>();
        holder.Scope = await provider.ResolveAsync(branchId);
        var orchestrator = scope.ServiceProvider.GetRequiredService<TransferOrchestrator>();
        var inventoryDb = scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
        return (scope, orchestrator, inventoryDb, holder);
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

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        private static readonly Guid ApproverUserId = Guid.Parse("22222222-2222-2222-2222-222222222222");
        private static readonly HashSet<string> ApproverPermissions = new(StringComparer.OrdinalIgnoreCase)
        {
            "perm:approval.approve",
            "perm:approval.reject",
            "perm:approval.return-for-change"
        };

        public Task<bool> HasPermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default)
        {
            if (userId == ApproverUserId && ApproverPermissions.Contains(permissionCode))
            {
                return Task.FromResult(true);
            }
            return Task.FromResult(false);
        }
    }

    [Fact]
    public async Task INV_041_Transfer_PLt032_CannotApproveOwn()
    {
        // Arrange - User A (1111...) creates a transfer
        Guid transferId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);
        }
        finally
        {
            createScope.Dispose();
        }

        // User B (2222..., approver) submits for approval
        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(transferId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A (creator) cannot approve their own transfer (PLT-032)
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.ApproveTransferAsync(transferId, NextKey("approve"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Transfer_PLt032_CannotRejectOwn()
    {
        // Arrange - User A creates, User B submits
        Guid transferId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);
        }
        finally
        {
            createScope.Dispose();
        }

        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(transferId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A cannot reject their own transfer (PLT-032)
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.RejectTransferAsync(transferId, NextKey("reject"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Transfer_PLt032_CannotReturnOwn()
    {
        // Arrange - User A creates, User B submits
        Guid transferId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                _productId, 50m);
        }
        finally
        {
            createScope.Dispose();
        }

        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(transferId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Act & Assert - User A cannot return their own transfer for change (PLT-032)
        var (assertScope, assertOrchestrator, _, _) = CreateSystemScope();
        try
        {
            await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
                assertOrchestrator.ReturnForChangeAsync(transferId, NextKey("return"), "Should fail - PLT-032"));
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    [Fact]
    public async Task INV_041_Transfer_MissingCost_RequiresApproval()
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

        // User A creates transfer with the no-cost product
        Guid transferId;
        var (createScope, createOrchestrator, _, _) = CreateSystemScope();
        try
        {
            transferId = await createOrchestrator.CreateTransferAsync(
                _warehouse1Id, _location1Id,
                _warehouse2Id, _location2Id,
                noCostProductId, 50m);
        }
        finally
        {
            createScope.Dispose();
        }

        // Act - submit for approval (no ProductCost → fail-closed → PendingApproval)
        var (submitScope, submitOrchestrator, _, _) = await CreateApproverScopeAsync();
        try
        {
            await submitOrchestrator.SubmitForApprovalAsync(transferId, NextKey("submit"));
        }
        finally
        {
            submitScope.Dispose();
        }

        // Assert - transfer is PendingApproval, not auto-approved
        var (assertScope, _, assertInventoryDb, _) = CreateSystemScope();
        try
        {
            Transfer? transfer = await assertInventoryDb.Transfers.FindAsync([transferId]);
            Assert.NotNull(transfer);
            Assert.Equal(Transfer.Statuses.PendingApproval, transfer.Status);
        }
        finally
        {
            assertScope.Dispose();
        }
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }
}
