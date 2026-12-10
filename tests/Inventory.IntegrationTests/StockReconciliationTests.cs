using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Contracts.Reconciliation;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Data;
using SupplyForge.Host.Data;
using Xunit;

namespace SupplyForge.Inventory.IntegrationTests;

public sealed class StockReconciliationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;
    private Guid _productId;
    private Guid _warehouseId;
    private Guid _locationId;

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
        _dbName = ThrowawayDatabase.NewName("InvRecon");
        await ThrowawayDatabase.CreateAsync(_dbName);
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create())) await md.Database.MigrateAsync();
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create())) await inv.Database.MigrateAsync();

        await SeedMasterDataAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));
        sc.AddScoped<IStockReconciliationService, StockReconciliationService>();
        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync() { (_services as IDisposable)?.Dispose(); await ThrowawayDatabase.DropAsync(_dbName); }

    private async Task SeedMasterDataAsync()
    {
        await using var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create());
        var company = new Company { Id = Company.SingletonId, LegalName = "T", BaseCurrency = "USD", Timezone = "UTC", DefaultLanguage = "en", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Companies.Add(company);
        var branch = new Branch { Id = Guid.NewGuid(), Code = "B", Name = "B", IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Branches.Add(branch);
        var uomId = Guid.NewGuid();
        md.UnitsOfMeasure.Add(new UnitOfMeasure { Id = uomId, Code = "EA", Name = "Each", CreatedAt = DateTimeOffset.UtcNow });
        var product = new Product { Id = Guid.NewGuid(), Code = "P", Name = "P", Status = "Active", BaseUnitOfMeasureId = uomId, CreatedAt = DateTimeOffset.UtcNow };
        md.Products.Add(product);
        var wh = new Warehouse { Id = Guid.NewGuid(), Code = "W", Name = "W", BranchId = branch.Id, IsActive = true, CreatedAt = DateTimeOffset.UtcNow };
        md.Warehouses.Add(wh);
        var loc = new StorageLocation { Id = Guid.NewGuid(), Code = "L", Name = "L", Type = "Storage", WarehouseId = wh.Id, IsActive = true, IsBlocked = false, CreatedAt = DateTimeOffset.UtcNow };
        md.StorageLocations.Add(loc);
        await md.SaveChangesAsync();
        _productId = product.Id; _warehouseId = wh.Id; _locationId = loc.Id;
    }

    private (IServiceScope Scope, IStockReconciliationService Service) CreateScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        return (scope, scope.ServiceProvider.GetRequiredService<IStockReconciliationService>());
    }

    private async Task<InventoryDbContext> GetDbContextAsync()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        return scope.ServiceProvider.GetRequiredService<InventoryDbContext>();
    }

    [Fact]
    public async Task INV_011_Reconciliation_NoDiscrepancies_WhenBalancesMatch()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 10m, CreatedAt = DateTimeOffset.UtcNow });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 10m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(0, r.DiscrepancyCount); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_ZeroBalanceWithMovements_IsNotDiscrepancy()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 0m, CreatedAt = DateTimeOffset.UtcNow });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 10m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Issue, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = -10m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(0, r.DiscrepancyCount); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_DetectsBalanceMismatch()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 10m, CreatedAt = DateTimeOffset.UtcNow });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 5m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(1, r.DiscrepancyCount); Assert.Equal("BalanceMismatch", r.Discrepancies[0].DiscrepancyType); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_DetectsOrphanedBalance()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 7m, CreatedAt = DateTimeOffset.UtcNow });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(1, r.DiscrepancyCount); Assert.Equal("OrphanedBalance", r.Discrepancies[0].DiscrepancyType); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_DetectsOrphanedMovements()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 4m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(1, r.DiscrepancyCount); Assert.Equal("OrphanedMovements", r.Discrepancies[0].DiscrepancyType); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_MultipleStockKeys()
    {
        // only one key scenario; assert total keys >=1
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 3m, CreatedAt = DateTimeOffset.UtcNow });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 3m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try { var r = await svc.ReconcileAsync(); Assert.Equal(0, r.DiscrepancyCount); Assert.True(r.TotalStockKeysChecked >= 1); } finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_011_Reconciliation_MultipleStockKeys_Exact()
    {
        await using var inv = await GetDbContextAsync();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, OnHand = 5m, CreatedAt = DateTimeOffset.UtcNow });
        inv.StockMovements.Add(new StockMovement { MovementId = Guid.NewGuid(), MovementType = StockMovement.MovementTypes.Receipt, ProductId = _productId, WarehouseId = _warehouseId, LocationId = _locationId, Qty = 5m, UnitCost = 0m, SourceDocumentType = "Test", SourceDocumentId = Guid.NewGuid(), CreatedAt = DateTimeOffset.UtcNow, BranchId = Guid.Empty });
        var loc2 = Guid.NewGuid();
        inv.StockBalances.Add(new StockBalance { ProductId = _productId, WarehouseId = _warehouseId, LocationId = loc2, OnHand = 9m, CreatedAt = DateTimeOffset.UtcNow });
        await inv.SaveChangesAsync();
        var (scope, svc) = CreateScope();
        try
        {
            var r = await svc.ReconcileAsync();
            Assert.Equal(2, r.TotalStockKeysChecked);
            Assert.Equal(1, r.DiscrepancyCount);
            Assert.Equal("OrphanedBalance", r.Discrepancies[0].DiscrepancyType);
        }
        finally { scope.Dispose(); }
    }
}
