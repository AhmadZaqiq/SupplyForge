using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using SupplyForge.Fulfillment.Infrastructure;
using SupplyForge.Fulfillment.Infrastructure.Data;
using SupplyForge.Host.Data;
using SupplyForge.Inventory.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Sales;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Notifications;

namespace SupplyForge.Fulfillment.IntegrationTests;

/// <summary>
/// Shared composition for the Fulfillment integration tests: real module
/// services over one throwaway database (never the dev DB), enlisted in one
/// ambient session — the same composition the Host builds, minus HTTP.
/// Seeds master data plus directly-confirmed Sales Orders with Inventory
/// reservations (the confirm path itself is covered by Sales tests).
/// </summary>
public sealed class FulfillmentTestFixture : IAsyncLifetime
{
    private ServiceProvider _services = null!;

    private string _dbName = string.Empty;

    public Guid BranchId { get; } = Guid.NewGuid();

    public Guid OtherBranchId { get; } = Guid.NewGuid();

    public Guid CustomerId { get; } = Guid.NewGuid();

    public Guid Product1Id { get; } = Guid.NewGuid();

    public Guid Product2Id { get; } = Guid.NewGuid();

    public Guid Warehouse1Id { get; } = Guid.NewGuid();

    public Guid Warehouse2Id { get; } = Guid.NewGuid();

    public Guid LocationA1Id { get; } = Guid.NewGuid();

    public Guid LocationB2Id { get; } = Guid.NewGuid();

    public Guid LocationWh2Id { get; } = Guid.NewGuid();

    public Guid Staging1Id { get; } = Guid.NewGuid();

    public Guid CarrierId { get; } = Guid.NewGuid();

    public Guid UserId { get; } = Guid.NewGuid();

    public Guid OtherUserId { get; } = Guid.NewGuid();

    public async Task InitializeAsync()
    {
        try
        {
            await InitializeCoreAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    private async Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("Fulfill");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            await md.Database.MigrateAsync();
        }
        await using (var pc = new PlatformCoreDbContext(PlatformCoreOptions()))
        {
            await pc.Database.MigrateAsync();
        }
        await using (var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create()))
        {
            await sales.Database.MigrateAsync();
        }
        await using (var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create()))
        {
            await inv.Database.MigrateAsync();
        }
        await using (var ful = new FulfillmentDbContext(FulfillmentOptions(), SystemBranchScope.Create()))
        {
            await ful.Database.MigrateAsync();
        }
        await using (var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create()))
        {
            await fin.Database.MigrateAsync();
        }
        await using (var integ = new IntegrationsDbContext(IntegrationsOptions()))
        {
            await integ.Database.MigrateAsync();
        }
        await using (var ship = new ShippingDbContext(ShippingOptions(), SystemBranchScope.Create()))
        {
            await ship.Database.MigrateAsync();
            // Seed a carrier for dispatch tests
            ship.Carriers.Add(new SupplyForge.Shipping.Domain.Carrier
            {
                Id = CarrierId,
                Name = "Test Carrier",
                Code = "TEST",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await ship.SaveChangesAsync();
        }

        await SeedMasterDataAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<INotificationStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Jobs.IJobRunStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser(UserId));
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseQuery,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Sales.Contracts.ISalesOrderQuery,
            SupplyForge.Sales.Infrastructure.SalesOrderQueryService>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationQuery,
            SupplyForge.Inventory.Infrastructure.ReservationQueryService>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseBranchResolver>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AvailabilityCalculator>();
        sc.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions { Enabled = true }));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.ReservationService>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationCommand>(
            sp => sp.GetRequiredService<SupplyForge.Inventory.Infrastructure.ReservationService>());
        sc.AddScoped<SupplyForge.Shared.Sequencing.IDocumentSequenceService>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.MasterData.Contracts.Customer.ICustomerQuery,
            SupplyForge.MasterData.Infrastructure.CustomerQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Product.IProductQuery,
            SupplyForge.MasterData.Infrastructure.ProductQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Tax.ITaxRateQuery,
            SupplyForge.MasterData.Infrastructure.TaxRateQuery>();
        sc.AddScoped<SupplyForge.Finance.Infrastructure.Services.CreditExposureService>();
        sc.AddScoped<SupplyForge.Finance.Contracts.Credit.IReserveCredit>(sp => sp.GetRequiredService<SupplyForge.Finance.Infrastructure.Services.CreditExposureService>());
        sc.AddScoped<SupplyForge.Finance.Contracts.Credit.IReleaseCredit>(sp => sp.GetRequiredService<SupplyForge.Finance.Infrastructure.Services.CreditExposureService>());
        sc.AddScoped<SupplyForge.Fulfillment.Contracts.IFulfillmentQuery, FulfillmentQueryService>();
        sc.AddScoped<SupplyForge.Fulfillment.Contracts.IDispatchQuery, DispatchQueryService>();
        sc.AddScoped<SupplyForge.Sales.Infrastructure.SalesOrderService>();
        sc.AddScoped<SupplyForge.Sales.Contracts.ISalesOrderStatusCommand>(sp => sp.GetRequiredService<SupplyForge.Sales.Infrastructure.SalesOrderService>());
        sc.AddScoped<SupplyForge.Shipping.Contracts.ICarrierQuery, SupplyForge.Shipping.Infrastructure.CarrierQueryService>();
        sc.AddScoped<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>();
        sc.AddScoped<SupplyForge.Shared.Outbox.IOutbox>(sp => sp.GetRequiredService<SupplyForge.Integrations.Infrastructure.Outbox.Outbox>());
        sc.AddScoped<FulfillmentService>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<SalesDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema)));
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));
        sc.AddDbContext<FulfillmentDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", FulfillmentDbContext.Schema)));
        sc.AddDbContext<FinanceDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema)));
        sc.AddDbContext<IntegrationsDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema)));
        sc.AddDbContext<ShippingDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", ShippingDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<SalesDbContext>(),
            sp.GetRequiredService<InventoryDbContext>(),
            sp.GetRequiredService<FinanceDbContext>(),
            sp.GetRequiredService<IntegrationsDbContext>(),
            sp.GetRequiredService<FulfillmentDbContext>()));

        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task SeedMasterDataAsync()
    {
        await using var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create());
        md.Companies.Add(new Company
        {
            Id = Company.SingletonId,
            LegalName = "T",
            BaseCurrency = "USD",
            Timezone = "UTC",
            DefaultLanguage = "en",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.Branches.Add(new Branch
        {
            Id = BranchId,
            Code = "BR1",
            Name = "Branch 1",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.Warehouses.Add(new Warehouse
        {
            Id = Warehouse1Id,
            BranchId = BranchId,
            Code = "WH1",
            Name = "Warehouse 1",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.Warehouses.Add(new Warehouse
        {
            Id = Warehouse2Id,
            BranchId = BranchId,
            Code = "WH2",
            Name = "Warehouse 2",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.StorageLocations.Add(new StorageLocation
        {
            Id = LocationB2Id,
            WarehouseId = Warehouse1Id,
            Code = "B2",
            Name = "B aisle 2",
            Type = "Storage",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.StorageLocations.Add(new StorageLocation
        {
            Id = LocationA1Id,
            WarehouseId = Warehouse1Id,
            Code = "A1",
            Name = "A aisle 1",
            Type = "Storage",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.StorageLocations.Add(new StorageLocation
        {
            Id = Staging1Id,
            WarehouseId = Warehouse1Id,
            Code = "STG1",
            Name = "Staging 1",
            Type = "Staging",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        md.StorageLocations.Add(new StorageLocation
        {
            Id = LocationWh2Id,
            WarehouseId = Warehouse2Id,
            Code = "A1",
            Name = "WH2 A1",
            Type = "Storage",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        });
        await md.SaveChangesAsync();
    }

    /// <summary>Seeds a confirmed Sales Order plus one reservation per line at the given locations.</summary>
    public async Task<Guid> SeedConfirmedOrderAsync(
        IReadOnlyList<(Guid ProductId, Guid WarehouseId, Guid LocationId, decimal Qty)> lines,
        string status = SalesOrderStatus.Confirmed,
        DateTimeOffset? requestedDelivery = null)
    {
        var salesOrderId = Guid.NewGuid();
        var confirmedAt = DateTimeOffset.UtcNow;
        await using (var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create()))
        {
            var order = new SalesOrder
            {
                Id = salesOrderId,
                OrderNumber = "SO-" + salesOrderId.ToString("N")[..8],
                BranchId = BranchId,
                CustomerId = CustomerId,
                Status = status,
                RequestedDelivery = requestedDelivery,
                ConfirmedAt = status == SalesOrderStatus.Draft ? null : confirmedAt,
                CreatedAt = confirmedAt,
            };
            var lineIds = new List<Guid>();
            foreach (var line in lines)
            {
                var lineId = Guid.NewGuid();
                lineIds.Add(lineId);
                order.Lines.Add(new SalesOrderLine
                {
                    Id = lineId,
                    ProductId = line.ProductId,
                    WarehouseId = line.WarehouseId,
                    Qty = line.Qty,
                    Unit = "EA",
                    UnitPrice = 10m,
                    Discount = 0m,
                    TaxRate = 0m,
                    NetAmount = line.Qty * 10m,
                    TaxAmount = 0m,
                    TotalAmount = line.Qty * 10m,
                });
            }
            sales.SalesOrders.Add(order);
            await sales.SaveChangesAsync();
            // Stash line ids for reservation seeding below via the order's lines order.
            await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
            for (int i = 0; i < lines.Count; i++)
            {
                inv.Reservations.Add(new Reservation
                {
                    Id = Guid.NewGuid(),
                    SalesOrderId = salesOrderId,
                    SalesOrderLineId = lineIds[i],
                    ProductId = lines[i].ProductId,
                    WarehouseId = lines[i].WarehouseId,
                    LocationId = lines[i].LocationId,
                    SellingBranchId = BranchId,
                    Qty = lines[i].Qty,
                    Status = ReservationStatus.Unpicked,
                    Priority = confirmedAt,
                    CreatedAt = confirmedAt,
                });
            }
            await inv.SaveChangesAsync();
        }

        return salesOrderId;
    }

    /// <summary>Seeds (or tops up) a StockBalance row for balance assertions.</summary>
    public async Task SeedBalanceAsync(Guid productId, Guid warehouseId, Guid locationId, decimal onHand, decimal reserved = 0m)
    {
        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        var balance = await inv.StockBalances.FirstOrDefaultAsync(b =>
            b.ProductId == productId && b.WarehouseId == warehouseId && b.LocationId == locationId);
        if (balance is null)
        {
            inv.StockBalances.Add(new SupplyForge.Inventory.Domain.StockBalance
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                LocationId = locationId,
                OnHand = onHand,
                Reserved = reserved,
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }
        else
        {
            balance.OnHand = onHand;
            balance.Reserved = reserved;
            balance.UpdatedAt = DateTimeOffset.UtcNow;
        }

        await inv.SaveChangesAsync();

        // The poster refuses outbound movements without a ProductCost (WAC-04).
        if (!await inv.ProductCosts.AnyAsync(c => c.ProductId == productId && c.WarehouseId == warehouseId))
        {
            inv.ProductCosts.Add(new SupplyForge.Inventory.Domain.ProductCost
            {
                ProductId = productId,
                WarehouseId = warehouseId,
                AvgCost = 10m,
                QtyOnHand = onHand,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
            });
            await inv.SaveChangesAsync();
        }
    }

    public IServiceScope CreateScope(ICurrentBranchScope scope)
    {
        var scopeObj = _services.CreateScope();
        var holder = scopeObj.ServiceProvider.GetRequiredService<BranchScopeHolder>();
        holder.Scope = scope;
        return scopeObj;
    }

    public ICurrentBranchScope BranchScope(params Guid[] branchIds) =>
        new RequestBranchScope(branchIds, isCompanyWide: false);

    public DbContextOptions<PlatformCoreDbContext> PlatformCoreOptions() =>
        new DbContextOptionsBuilder<PlatformCoreDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)).Options;

    public DbContextOptions<MasterDataDbContext> MasterDataOptions() =>
        new DbContextOptionsBuilder<MasterDataDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)).Options;

    public DbContextOptions<SalesDbContext> SalesOptions() =>
        new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema)).Options;

    public DbContextOptions<InventoryDbContext> InventoryOptions() =>
        new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)).Options;

    public DbContextOptions<FinanceDbContext> FinanceOptions() =>
        new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema)).Options;

    public DbContextOptions<IntegrationsDbContext> IntegrationsOptions() =>
        new DbContextOptionsBuilder<IntegrationsDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", IntegrationsDbContext.Schema)).Options;

    public DbContextOptions<ShippingDbContext> ShippingOptions() =>
        new DbContextOptionsBuilder<ShippingDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ShippingDbContext.Schema)).Options;

    public DbContextOptions<FulfillmentDbContext> FulfillmentOptions() =>
        new DbContextOptionsBuilder<FulfillmentDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FulfillmentDbContext.Schema)).Options;

    private sealed class TestCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;

        public bool IsAuthenticated => true;
    }

    private sealed class TestCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => Guid.NewGuid().ToString();
    }
}
