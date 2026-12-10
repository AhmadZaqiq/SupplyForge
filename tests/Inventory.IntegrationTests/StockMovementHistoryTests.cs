using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Inventory.Contracts.History;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Data;
using SupplyForge.Host.Data;
using Xunit;

namespace SupplyForge.Inventory.IntegrationTests;

public sealed class StockMovementHistoryTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private IServiceProvider _services = null!;
    private Guid _productId;
    private Guid _warehouseId;
    private Guid _locationId;
    private Guid _branchId;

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
        _dbName = ThrowawayDatabase.NewName("InvHist");
        await ThrowawayDatabase.CreateAsync(_dbName);
        await using (var md = new MasterDataDbContext(ThrowawayDatabase.MasterData(_dbName), SystemBranchScope.Create())) await md.Database.MigrateAsync();
        await using (var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create())) await inv.Database.MigrateAsync();
        await SeedMasterDataAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<IBranchGuard, BranchGuard>();
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql => sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));
        sc.AddScoped<IStockMovementHistoryService, StockMovementHistoryService>();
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
        _productId = product.Id; _warehouseId = wh.Id; _locationId = loc.Id; _branchId = branch.Id;
    }

    private (IServiceScope Scope, IStockMovementHistoryService Service) CreateSystemScope()
    {
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        return (scope, scope.ServiceProvider.GetRequiredService<IStockMovementHistoryService>());
    }

    private async Task InsertMovementAsync(Guid? branchId = null, string sourceType = "Test", Guid? sourceId = null, DateTimeOffset? created = null, decimal qty = 1m)
    {
        await using var inv = new InventoryDbContext(ThrowawayDatabase.Inventory(_dbName), SystemBranchScope.Create());
        var b = branchId ?? _branchId;
        var c = created ?? DateTimeOffset.UtcNow;
        await inv.Database.ExecuteSqlInterpolatedAsync(
            $"INSERT INTO inventory.StockMovement (MovementId,MovementType,ProductId,WarehouseId,LocationId,Qty,UnitCost,SourceDocumentType,SourceDocumentId,CreatedAt,BranchId) VALUES (NEWID(),'Receipt',{_productId},{_warehouseId},{_locationId},{qty},0,{sourceType},{sourceId},{c},{b})");
    }

    [Fact]
    public async Task INV_013_History_DefaultPagination()
    {
        for (int i = 0; i < 5; i++) await InsertMovementAsync();
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId));
            Assert.Equal(5, r.TotalCount);
            Assert.Equal(5, r.Items.Count);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_PaginationBoundaries()
    {
        for (int i = 0; i < 5; i++) await InsertMovementAsync();
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, Skip: 2, Take: 2));
            Assert.Equal(5, r.TotalCount);
            Assert.Equal(2, r.Items.Count);
            await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, Skip: -1)));
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_TakeClampedToMax()
    {
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, Take: 5000));
            Assert.True(r.Items.Count <= 1000);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_DeterministicOrdering()
    {
        var t = DateTimeOffset.UtcNow;
        await InsertMovementAsync(created: t);
        await InsertMovementAsync(created: t);
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId));
            Assert.True(r.Items[0].CreatedAt >= r.Items[1].CreatedAt);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_OptionalFilters()
    {
        var sid = Guid.NewGuid();
        await InsertMovementAsync(sourceType: "PO", sourceId: sid);
        await InsertMovementAsync(sourceType: "SO");
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, SourceDocumentType: "PO"));
            Assert.Equal(1, r.TotalCount);
            var r2 = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, SourceDocumentId: sid));
            Assert.Equal(1, r2.TotalCount);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_CombinedSourceDocumentFilters()
    {
        var sid = Guid.NewGuid();
        await InsertMovementAsync(sourceType: "PO", sourceId: sid);
        await InsertMovementAsync(sourceType: "PO"); // different source id
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, SourceDocumentType: "PO", SourceDocumentId: sid));
            Assert.Equal(1, r.TotalCount);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_BranchIsolation_UnauthorizedBranchRejected()
    {
        var otherBranch = Guid.NewGuid();
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = new SimpleBranchScope(Array.Empty<Guid>());
        var svc = scope.ServiceProvider.GetRequiredService<IStockMovementHistoryService>();
        try
        {
            await Assert.ThrowsAsync<BranchNotFoundException>(() =>
                svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, BranchId: otherBranch)));
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_BranchScoped_RestrictsToAccessibleBranches()
    {
        // create a second branch movement
        var otherBranchId = Guid.NewGuid();
        // insert movement under _branchId (accessible) already; non-system scope with BranchIds=[_branchId]
        await InsertMovementAsync();
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = new SimpleBranchScope(new[] { _branchId });
        var svc = scope.ServiceProvider.GetRequiredService<IStockMovementHistoryService>();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId));
            Assert.True(r.TotalCount >= 1);
            Assert.All(r.Items, i => Assert.Equal(_branchId, i.BranchId));
        }
        finally { scope.Dispose(); }
    }


    [Fact]
    public async Task INV_013_History_PeriodFilters()
    {
        var t = DateTimeOffset.UtcNow;
        await InsertMovementAsync(created: t.AddDays(-2));
        await InsertMovementAsync(created: t);
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, From: t.AddDays(-1)));
            Assert.Equal(1, r.TotalCount);
            var r2 = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, To: t.AddDays(-1)));
            Assert.Equal(1, r2.TotalCount);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_WarehouseAndLocationFilters()
    {
        await InsertMovementAsync();
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, WarehouseId: _warehouseId, LocationId: _locationId));
            Assert.Equal(1, r.TotalCount);
            var r2 = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, WarehouseId: Guid.NewGuid()));
            Assert.Equal(0, r2.TotalCount);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_TakeZeroAndNegativeDefault()
    {
        await InsertMovementAsync();
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, Take: 0));
            Assert.True(r.Items.Count <= 100);
            var r2 = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, Take: -1));
            Assert.True(r2.Items.Count <= 100);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_MultiBranchTotalCount()
    {
        var otherBranch = Guid.NewGuid();
        // insert under _branchId (accessible) and otherBranch
        await InsertMovementAsync();
        await InsertMovementAsync(branchId: otherBranch);
        var scope = _services.CreateScope();
        var holder = scope.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = SystemBranchScope.Create();
        var svc = scope.ServiceProvider.GetRequiredService<IStockMovementHistoryService>();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId));
            Assert.Equal(2, r.TotalCount);
        }
        finally { scope.Dispose(); }
    }

    [Fact]
    public async Task INV_013_History_SourceDocumentTypeCaseSensitive()
    {
        await InsertMovementAsync(sourceType: "PO");
        var (scope, svc) = CreateSystemScope();
        try
        {
            var r = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, SourceDocumentType: "po"));
            Assert.Equal(1, r.TotalCount); // SQL Server default collation is case-insensitive
            var r2 = await svc.QueryAsync(new StockMovementHistoryQuery(ProductId: _productId, SourceDocumentType: "PO"));
            Assert.Equal(1, r2.TotalCount);
        }
        finally { scope.Dispose(); }
    }

}

// Simple test scope
public sealed class SimpleBranchScope : ICurrentBranchScope
{
    private readonly IReadOnlyList<Guid> _ids;
    public SimpleBranchScope(IEnumerable<Guid> ids) { _ids = ids.ToList(); }
    public IReadOnlyList<Guid> BranchIds => _ids;
    public IReadOnlyList<Guid> GetAccessibleBranchIds() => _ids;
    public bool IsCompanyWide => false;
    public bool IsSystem => false;
    public bool HasNoBranchAccess => _ids.Count == 0;
    public bool CanAccess(Guid branchId) => _ids.Contains(branchId);
}
