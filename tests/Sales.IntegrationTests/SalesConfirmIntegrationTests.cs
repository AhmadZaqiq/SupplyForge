using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.Host.Data;
using SupplyForge.Inventory.Domain;
using SupplyForge.Inventory.Infrastructure;
using SupplyForge.Inventory.Infrastructure.Data;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Tax;
using SupplyForge.MasterData.Domain;
using SupplyForge.MasterData.Infrastructure.Data;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Sales.Infrastructure;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Sales.IntegrationTests;

/// <summary>
/// Sales Confirmation integration tests (SAL-031/032/060/024/052) on a real SQL
/// Server throwaway database with the REAL ambient transaction (Sales + Finance +
/// Platform Core + Master Data enlisted) and the REAL credit reservation
/// (<see cref="CreditExposureService"/>). Proves atomic credit reservation at
/// commit, the credit gate, ConfirmedAt immutability, idempotent replay, branch
/// isolation, cancellation credit release, and atomic rollback across Sales and
/// Finance. The shared development database is never modified.
/// <para>
/// <b>Scope:</b> the stock reservation (SAL-041, D-14) is intentionally NOT wired
/// — it is blocked on owner approval. These tests cover the credit-confirmed core.
/// </para>
/// </summary>
public sealed class SalesConfirmIntegrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;
    private ServiceProvider _services = null!;
    private Guid _branchId;
    private Guid _customerId;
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
        _dbName = ThrowawayDatabase.NewName("SalesConfirm");
        await ThrowawayDatabase.CreateAsync(_dbName);

        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            await md.Database.MigrateAsync();
        }
        await using (var pc = new PlatformCoreDbContext(PlatformCoreOptions()))
        {
            await pc.Database.MigrateAsync();
        }
        await using (var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create()))
        {
            await fin.Database.MigrateAsync();
        }
        await using (var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create()))
        {
            await sales.Database.MigrateAsync();
        }
        await using (var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create()))
        {
            await inv.Database.MigrateAsync();
        }

        await SeedAsync();

        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IDocumentSequenceService>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Notifications.INotificationStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Jobs.IJobRunStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<ICustomerQuery, SupplyForge.MasterData.Infrastructure.CustomerQuery>();
        sc.AddScoped<IProductQuery, SupplyForge.MasterData.Infrastructure.ProductQuery>();
        sc.AddScoped<ITaxRateQuery, SupplyForge.MasterData.Infrastructure.TaxRateQuery>();
        sc.AddScoped<CreditExposureService>();
        sc.AddScoped<IReserveCredit>(sp => sp.GetRequiredService<CreditExposureService>());
        sc.AddScoped<IReleaseCredit>(sp => sp.GetRequiredService<CreditExposureService>());
        sc.AddScoped<ICreditExposureQuery>(sp => sp.GetRequiredService<CreditExposureService>());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SalesOrderService>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseBranchResolver>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseQuery,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AvailabilityCalculator>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Availability.IAvailabilityQueryService,
            SupplyForge.Inventory.Infrastructure.AvailabilityQueryService>();
        sc.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions { Enabled = true }));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.ReservationService>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationCommand>(
            sp => sp.GetRequiredService<SupplyForge.Inventory.Infrastructure.ReservationService>());
        sc.AddScoped<ISalesOrderQuery, SalesOrderQueryService>();

        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<FinanceDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema)));
        sc.AddDbContext<SalesDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema)));
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));

        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<SalesDbContext>(),
            sp.GetRequiredService<FinanceDbContext>(),
            sp.GetRequiredService<InventoryDbContext>()));

        _services = sc.BuildServiceProvider();
    }

    public async Task DisposeAsync()
    {
        (_services as IDisposable)?.Dispose();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private DbContextOptions<MasterDataDbContext> MasterDataOptions() =>
        new DbContextOptionsBuilder<MasterDataDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)).Options;

    private DbContextOptions<PlatformCoreDbContext> PlatformCoreOptions() =>
        new DbContextOptionsBuilder<PlatformCoreDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)).Options;

    private DbContextOptions<FinanceDbContext> FinanceOptions() =>
        new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema)).Options;

    private DbContextOptions<SalesDbContext> SalesOptions() =>
        new DbContextOptionsBuilder<SalesDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema)).Options;

    private DbContextOptions<InventoryDbContext> InventoryOptions() =>
        new DbContextOptionsBuilder<InventoryDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)).Options;

    private async Task SeedAsync()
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
        var branch = new Branch
        {
            Id = Guid.NewGuid(),
            Code = "BR1",
            Name = "B1",
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Branches.Add(branch);
        var customer = new Customer
        {
            Id = Guid.NewGuid(),
            Code = "C1",
            Name = "Customer 1",
            Status = CustomerStatus.Active,
            CreditLimit = 1000m,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Customers.Add(customer);
        var uom = new UnitOfMeasure
        {
            Id = Guid.NewGuid(),
            Code = "EA",
            Name = "Each",
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.UnitsOfMeasure.Add(uom);
        var product = new Product
        {
            Id = Guid.NewGuid(),
            Code = "P1",
            Name = "P1",
            Status = "Active",
            BaseUnitOfMeasureId = uom.Id,
            DefaultPrice = 10m,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Products.Add(product);
        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(),
            Code = "WH1",
            Name = "W1",
            BranchId = branch.Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var location = new StorageLocation
        {
            Id = Guid.NewGuid(),
            Code = "L1",
            Name = "L1",
            Type = "Storage",
            WarehouseId = warehouse.Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Warehouses.Add(warehouse);
        md.StorageLocations.Add(location);
        await md.SaveChangesAsync();

        _branchId = branch.Id;
        _customerId = customer.Id;
        _productId = product.Id;
        _warehouseId = warehouse.Id;
        _locationId = location.Id;
    }

    private IServiceScope CreateScope(ICurrentBranchScope scope)
    {
        var s = _services.CreateScope();
        s.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope = scope;
        return s;
    }

    private IServiceScope CreateSystemScope() => CreateScope(SystemBranchScope.Create());

    private async Task<Guid> CreateDraftAsync(ICurrentBranchScope scope, Guid? billing = null, Guid? shipping = null, decimal qty = 2m)
    {
        using var s = CreateScope(scope);
        var service = s.ServiceProvider.GetRequiredService<SalesOrderService>();
        var command = new CreateSalesOrderCommand(
            _branchId, _customerId, billing, shipping, "Net 30", null, "n",
            new[] { new SalesOrderLineInput(_productId, qty, "ea", 0m, null) });
        return await service.CreateDraftAsync(command, Guid.NewGuid().ToString());
    }

    [Fact]
    public async Task SAL_032_Confirm_Success_ReservesCreditAndSetsConfirmedAt()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await service.ConfirmAsync(orderId, "k1");

        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Confirmed, order.Status);
        Assert.NotNull(order.ConfirmedAt);
        Assert.NotNull(order.OrderNumber);

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        var exposure = await fin.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(20m, exposure.OpenOrderExposure); // 2 × 10
    }

    [Fact]
    public async Task SAL_060_Confirm_OverLimit_Blocked_NoExposure()
    {
        // Seed a low-limit customer via a fresh order on a new customer.
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        // Drop the limit to 10 so the 20 total exceeds it.
        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            var customer = await md.Customers.SingleAsync(c => c.Id == _customerId);
            customer.CreditLimit = 10m;
            await md.SaveChangesAsync();
        }

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k1"));

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task SAL_032_Confirm_NoAddress_Rejected()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: null, shipping: null);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k1"));
    }

    [Fact]
    public async Task SAL_032_Confirm_InactiveCustomer_Rejected()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            var customer = await md.Customers.SingleAsync(c => c.Id == _customerId);
            customer.Status = "Blocked";
            await md.SaveChangesAsync();
        }

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k1"));
    }

    [Fact]
    public async Task IDEM_Confirm_Duplicate_IdempotentReplay()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await service.ConfirmAsync(orderId, "k1");
        await service.ConfirmAsync(orderId, "k1"); // replay

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        var exposure = await fin.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(20m, exposure.OpenOrderExposure);
        Assert.Single(await fin.CreditReservations.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task IDEM_Confirm_ConcurrentSameKey_ExactlyOneCreditReservation()
    {
        // Two concurrent confirms of the same order with the SAME idempotency key,
        // released together by a barrier so both reach the atomic claim near-simultaneously.
        // The real store claims the key atomically: exactly one executes; the loser either
        // replays (AlreadyCompleted) or is rejected InProgress (IDEM-05). Either way the
        // atomic credit reservation (MOD-12) happens exactly once and the order confirms once.
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var s1 = CreateSystemScope();
        using var s2 = CreateSystemScope();
        var svc1 = s1.ServiceProvider.GetRequiredService<SalesOrderService>();
        var svc2 = s2.ServiceProvider.GetRequiredService<SalesOrderService>();

        var barrier = new Barrier(2);
        async Task<Exception?> Run(SalesOrderService svc)
        {
            // Yield first so both Run() calls return a pending task before either
            // blocks on the barrier (otherwise the first await would deadlock).
            await Task.Yield();
            barrier.SignalAndWait();
            try
            {
                await svc.ConfirmAsync(orderId, "same-key");
                return null;
            }
            catch (Exception ex)
            {
                return ex;
            }
        }

        Task<Exception?> t1 = Task.Run(() => Run(svc1));
        Task<Exception?> t2 = Task.Run(() => Run(svc2));
        Exception? ex1 = await t1;
        Exception? ex2 = await t2;

        // Exactly one credit reservation persists, for the full order total (2 × 10).
        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        List<CreditReservation> reservations = await fin.CreditReservations.IgnoreQueryFilters().ToListAsync();
        Assert.Single(reservations);
        Assert.Equal(20m, reservations[0].ReservedAmount);

        // The order is Confirmed exactly once, with ConfirmedAt set.
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        SalesOrder order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Confirmed, order.Status);
        Assert.NotNull(order.ConfirmedAt);

        // At least one call succeeded; the other either replayed (null) or was rejected IDEM-05.
        Assert.True(ex1 is null || ex2 is null, "At least one concurrent confirm must succeed.");
    }

    [Fact]
    public async Task BRN_Confirm_ForeignBranch_Rejected()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope =
            new RequestBranchScope(new[] { Guid.NewGuid() }, isCompanyWide: false);
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await Assert.ThrowsAsync<BranchNotFoundException>(() => service.ConfirmAsync(orderId, "k1"));
    }

    [Fact]
    public async Task SEC_12_IDOR_ForeignBranch_CannotReadOrMutateSalesOrder()
    {
        // SEC-12 / BRN-011…014 IDOR leg for the first branch-owned resource (Sales
        // Order). A user scoped to a DIFFERENT branch must not be able to read the
        // order (global query filter → null, no existence leak) or mutate it (branch
        // guard → BranchNotFoundException, 404 not 403). The owning branch still can.
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());

        // Owning (system) scope can read it — proves the resource exists and the
        // assertions below are meaningful, not just "everything is null".
        using (var owner = CreateSystemScope())
        {
            var ownerQuery = owner.ServiceProvider.GetRequiredService<ISalesOrderQuery>();
            Assert.NotNull(await ownerQuery.GetSalesOrderAsync(orderId));
            Assert.NotNull(await ownerQuery.GetSalesOrderDetailAsync(orderId));
        }

        using var foreign = _services.CreateScope();
        foreign.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope =
            new RequestBranchScope(new[] { Guid.NewGuid() }, isCompanyWide: false);

        var query = foreign.ServiceProvider.GetRequiredService<ISalesOrderQuery>();
        Assert.Null(await query.GetSalesOrderAsync(orderId));
        Assert.Null(await query.GetSalesOrderDetailAsync(orderId));

        var service = foreign.ServiceProvider.GetRequiredService<SalesOrderService>();
        await Assert.ThrowsAsync<BranchNotFoundException>(() => service.ConfirmAsync(orderId, "k1"));
        await Assert.ThrowsAsync<BranchNotFoundException>(() => service.CancelAsync(orderId, "r", "k2"));
        await Assert.ThrowsAsync<BranchNotFoundException>(() =>
            service.UpdateDraftLinesAsync(
                orderId,
                new[] { new SalesOrderLineInput(_productId, 1m, "ea", 0m, null) },
                "k3"));

        // The order is untouched: still a Draft in its own branch.
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        SalesOrder order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Draft, order.Status);
    }

    [Fact]
    public async Task SAL_024_ConfirmedAt_Immutable_SecondConfirmRejected()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k1");

        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var first = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        DateTimeOffset confirmedAt = first.ConfirmedAt!.Value;

        // A second confirm (different key) must be rejected — only Draft confirms.
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k2"));

        await using var sales2 = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var second = await sales2.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(confirmedAt, second.ConfirmedAt);
    }

    [Fact]
    public async Task SAL_052_Cancel_ReleasesCredit_KeepsConfirmedAt()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k1");

        await service.CancelAsync(orderId, "customer request", "c1");

        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Cancelled, order.Status);
        Assert.NotNull(order.ConfirmedAt); // kept — was confirmed then cancelled

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        var exposure = await fin.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(0m, exposure.OpenOrderExposure);
    }

    [Fact]
    public async Task MOD_TXN_Confirm_AtomicRollback_WhenSequenceFails()
    {
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid());

        // A sequence service that throws AFTER the credit reservation: the whole
        // ambient TXN must roll back, leaving no credit exposure and no confirmed order.
        var sc = new ServiceCollection();
        sc.AddLogging();
        sc.AddSingleton(TimeProvider.System);
        sc.AddScoped<BranchScopeHolder>();
        sc.AddScoped<ICurrentBranchScope>(sp => sp.GetRequiredService<BranchScopeHolder>().Scope);
        sc.AddScoped<PlatformSharedServices>();
        sc.AddScoped<IAuditWriter>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IIdempotencyStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<IDocumentSequenceService, ThrowingSequenceService>();
        sc.AddScoped<SupplyForge.Shared.Notifications.INotificationStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<SupplyForge.Shared.Jobs.IJobRunStore>(sp => sp.GetRequiredService<PlatformSharedServices>());
        sc.AddScoped<ICurrentUser>(_ => new TestCurrentUser());
        sc.AddScoped<ICorrelationIdProvider>(_ => new TestCorrelationIdProvider());
        sc.AddScoped<ICustomerQuery, SupplyForge.MasterData.Infrastructure.CustomerQuery>();
        sc.AddScoped<IProductQuery, SupplyForge.MasterData.Infrastructure.ProductQuery>();
        sc.AddScoped<ITaxRateQuery, SupplyForge.MasterData.Infrastructure.TaxRateQuery>();
        sc.AddScoped<CreditExposureService>();
        sc.AddScoped<IReserveCredit>(sp => sp.GetRequiredService<CreditExposureService>());
        sc.AddScoped<IReleaseCredit>(sp => sp.GetRequiredService<CreditExposureService>());
        sc.AddScoped<IBranchGuard>(sp => new BranchGuard(sp.GetRequiredService<ICurrentBranchScope>()));
        sc.AddScoped<SalesOrderService>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseBranchResolver,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseBranchResolver>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseQuery,
            SupplyForge.MasterData.Infrastructure.Warehouse.WarehouseQuery>();
        sc.AddScoped<SupplyForge.MasterData.Contracts.Location.ILocationQuery,
            SupplyForge.MasterData.Infrastructure.Location.LocationQuery>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.AvailabilityCalculator>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Availability.IAvailabilityQueryService,
            SupplyForge.Inventory.Infrastructure.AvailabilityQueryService>();
        sc.AddSingleton(Microsoft.Extensions.Options.Options.Create(
            new SupplyForge.Inventory.Infrastructure.InventoryReservationOptions { Enabled = true }));
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.StockMovementPoster>();
        sc.AddScoped<SupplyForge.Inventory.Infrastructure.ReservationService>();
        sc.AddScoped<SupplyForge.Inventory.Contracts.Reservation.IReservationCommand>(
            sp => sp.GetRequiredService<SupplyForge.Inventory.Infrastructure.ReservationService>());
        sc.AddDbContext<PlatformCoreDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema)));
        sc.AddDbContext<MasterDataDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", MasterDataDbContext.Schema)));
        sc.AddDbContext<FinanceDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema)));
        sc.AddDbContext<SalesDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", SalesDbContext.Schema)));
        sc.AddDbContext<InventoryDbContext>(o => o.UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
            sql.MigrationsHistoryTable("__EFMigrationsHistory", InventoryDbContext.Schema)));
        sc.AddScoped<IDbSessionFactory>(sp => new AmbientDbSessionFactory(
            sp.GetRequiredService<PlatformCoreDbContext>(),
            sp.GetRequiredService<MasterDataDbContext>(),
            sp.GetRequiredService<SalesDbContext>(),
            sp.GetRequiredService<FinanceDbContext>(),
            sp.GetRequiredService<InventoryDbContext>()));
        using var failing = sc.BuildServiceProvider();

        using var scope = failing.CreateScope();
        scope.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope = SystemBranchScope.Create();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k1"));

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Draft, order.Status);
        Assert.Null(order.ConfirmedAt);
    }

    // ---------------------------------------------------------------------
    // SAL-044 warehouse selection (agent-default rule — see SalesOrderService):
    // best availability inside the selling branch, ties by (Code, Id) order,
    // inactive warehouses excluded, no warehouse => domain-error rollback.
    // ---------------------------------------------------------------------

    private async Task<(Guid WarehouseId, Guid LocationId)> SeedWarehouseAsync(string code, bool isActive = true)
    {
        await using var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create());
        var warehouse = new Warehouse
        {
            Id = Guid.NewGuid(),
            Code = code,
            Name = code,
            BranchId = _branchId,
            IsActive = isActive,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        var location = new StorageLocation
        {
            Id = Guid.NewGuid(),
            Code = "L-" + code,
            Name = "L-" + code,
            Type = "Storage",
            WarehouseId = warehouse.Id,
            IsActive = true,
            CreatedAt = DateTimeOffset.UtcNow,
        };
        md.Warehouses.Add(warehouse);
        md.StorageLocations.Add(location);
        await md.SaveChangesAsync();
        return (warehouse.Id, location.Id);
    }

    private async Task SeedStockAsync(Guid warehouseId, Guid locationId, decimal qty)
    {
        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        inv.StockBalances.Add(new StockBalance
        {
            ProductId = _productId,
            WarehouseId = warehouseId,
            LocationId = locationId,
            OnHand = qty,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        inv.ProductCosts.Add(new ProductCost
        {
            ProductId = _productId,
            WarehouseId = warehouseId,
            AvgCost = 10m,
            QtyOnHand = qty,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
        });
        await inv.SaveChangesAsync();
    }

    private async Task<Guid?> ChosenWarehouseAsync(Guid orderId)
    {
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var line = await sales.SalesOrderLines.SingleAsync(l => l.SalesOrderId == orderId);
        return line.WarehouseId;
    }

    [Fact]
    public async Task SAL_044_Confirm_SelectsWarehouseWithBestAvailability()
    {
        var (warehouse2Id, location2Id) = await SeedWarehouseAsync("WH2");
        await SeedStockAsync(_warehouseId, _locationId, 3m);
        await SeedStockAsync(warehouse2Id, location2Id, 10m);

        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-sel-best");

        Assert.Equal(warehouse2Id, await ChosenWarehouseAsync(orderId));
    }

    [Fact]
    public async Task SAL_044_Confirm_TieBreaksByWarehouseCodeOrder()
    {
        var (warehouse2Id, location2Id) = await SeedWarehouseAsync("WH2");
        await SeedStockAsync(_warehouseId, _locationId, 5m);
        await SeedStockAsync(warehouse2Id, location2Id, 5m);

        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-sel-tie");

        Assert.Equal(_warehouseId, await ChosenWarehouseAsync(orderId));
    }

    [Fact]
    public async Task SAL_044_Confirm_AllZeroAvailability_FirstActiveWarehouse()
    {
        await SeedWarehouseAsync("WH2");

        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-sel-zero");

        Assert.Equal(_warehouseId, await ChosenWarehouseAsync(orderId));
    }

    [Fact]
    public async Task SAL_044_Confirm_InactiveWarehouseExcluded()
    {
        var (inactiveId, inactiveLocationId) = await SeedWarehouseAsync("WH0", isActive: false);
        await SeedStockAsync(inactiveId, inactiveLocationId, 99m);

        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-sel-inactive");

        Assert.Equal(_warehouseId, await ChosenWarehouseAsync(orderId));
    }

    [Fact]
    public async Task SAL_044_Confirm_NoWarehouseInSellingBranch_RejectedAndRolledBack()
    {
        Guid bareBranchId;
        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            var bareBranch = new Branch
            {
                Id = Guid.NewGuid(),
                Code = "BR-BARE",
                Name = "Bare",
                IsActive = true,
                CreatedAt = DateTimeOffset.UtcNow,
            };
            md.Branches.Add(bareBranch);
            await md.SaveChangesAsync();
            bareBranchId = bareBranch.Id;
        }

        Guid orderId;
        using (var s = CreateSystemScope())
        {
            var service = s.ServiceProvider.GetRequiredService<SalesOrderService>();
            orderId = await service.CreateDraftAsync(
                new CreateSalesOrderCommand(
                    bareBranchId, _customerId, Guid.NewGuid(), null, "Net 30", null, "n",
                    new[] { new SalesOrderLineInput(_productId, 2m, "ea", 0m, null) }),
                Guid.NewGuid().ToString());
        }

        using var scope = CreateSystemScope();
        var confirm = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => confirm.ConfirmAsync(orderId, "k-sel-none"));
        Assert.Contains("SAL-044", ex.Message);

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
        Assert.Null(await ChosenWarehouseAsync(orderId));
    }

    // ---------------------------------------------------------------------
    // SAL-041/042/052 stock reservation wiring (SAL-RESERVE-1): confirm-time
    // reservation inside the credit TXN, partial backorder, cancel-line and
    // cancel release with re-allocation, flag-OFF fail-closed behaviour.
    // ---------------------------------------------------------------------

    private async Task<Guid> CreateDraftLinesAsync(params decimal[] qtys)
    {
        using var s = CreateSystemScope();
        var service = s.ServiceProvider.GetRequiredService<SalesOrderService>();
        var command = new CreateSalesOrderCommand(
            _branchId, _customerId, Guid.NewGuid(), null, "Net 30", null, "n",
            qtys.Select(q => new SalesOrderLineInput(_productId, q, "ea", 0m, null)).ToArray());
        return await service.CreateDraftAsync(command, Guid.NewGuid().ToString());
    }

    private async Task<List<SalesOrderLine>> LoadLinesAsync(Guid orderId)
    {
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        return await sales.SalesOrderLines.Where(l => l.SalesOrderId == orderId).ToListAsync();
    }

    private async Task<StockBalance> LoadBalanceAsync()
    {
        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        return await inv.StockBalances.SingleAsync(b => b.ProductId == _productId && b.WarehouseId == _warehouseId);
    }

    private SalesOrderService BuildServiceWithReservation(
        IServiceScope scope, SupplyForge.Inventory.Contracts.Reservation.IReservationCommand reservation) =>
        new(
            scope.ServiceProvider.GetRequiredService<SalesDbContext>(),
            scope.ServiceProvider.GetRequiredService<ICurrentUser>(),
            scope.ServiceProvider.GetRequiredService<IIdempotencyStore>(),
            scope.ServiceProvider.GetRequiredService<IProductQuery>(),
            scope.ServiceProvider.GetRequiredService<ITaxRateQuery>(),
            scope.ServiceProvider.GetRequiredService<ICustomerQuery>(),
            scope.ServiceProvider.GetRequiredService<IBranchGuard>(),
            scope.ServiceProvider.GetRequiredService<IAuditWriter>(),
            scope.ServiceProvider.GetRequiredService<IDbSessionFactory>(),
            scope.ServiceProvider.GetRequiredService<IReserveCredit>(),
            scope.ServiceProvider.GetRequiredService<IReleaseCredit>(),
            scope.ServiceProvider.GetRequiredService<IDocumentSequenceService>(),
            scope.ServiceProvider.GetRequiredService<SupplyForge.MasterData.Contracts.Warehouse.IWarehouseQuery>(),
            scope.ServiceProvider.GetRequiredService<SupplyForge.Inventory.Contracts.Availability.IAvailabilityQueryService>(),
            reservation);

    [Fact]
    public async Task SAL_041_Confirm_ReservesStockPerLine()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 4m);
        Guid lineId = (await LoadLinesAsync(orderId)).Single().Id;

        using var scope = CreateSystemScope();
        await scope.ServiceProvider.GetRequiredService<SalesOrderService>().ConfirmAsync(orderId, "k-res");

        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Confirmed, order.Status);

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        var reservation = await inv.Reservations.SingleAsync(r => r.SalesOrderId == orderId);
        Assert.Equal(lineId, reservation.SalesOrderLineId);
        Assert.Equal(_productId, reservation.ProductId);
        Assert.Equal(_warehouseId, reservation.WarehouseId);
        Assert.Equal(_branchId, reservation.SellingBranchId);
        Assert.Equal(4m, reservation.Qty);
        Assert.Equal(order.ConfirmedAt, reservation.Priority);
        Assert.Equal(ReservationStatus.Unpicked, reservation.Status);
        Assert.Equal(4m, (await LoadBalanceAsync()).Reserved);
    }

    [Fact]
    public async Task SAL_041_Confirm_CreditDecline_RollsBackWithNoReservation()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 2m);
        await using (var md = new MasterDataDbContext(MasterDataOptions(), SystemBranchScope.Create()))
        {
            var customer = await md.Customers.SingleAsync(c => c.Id == _customerId);
            customer.CreditLimit = 10m;
            await md.SaveChangesAsync();
        }

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ConfirmAsync(orderId, "k-credit-fail"));

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        Assert.Empty(await inv.Reservations.ToListAsync());
        Assert.Empty(await inv.Backorders.ToListAsync());
        Assert.Equal(0m, (await LoadBalanceAsync()).Reserved);
    }

    [Fact]
    public async Task SAL_041_Confirm_ReservationFailure_RollsBackCreditAtomically()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 4m);

        using var scope = CreateSystemScope();
        var service = BuildServiceWithReservation(scope, new ThrowingReservationCommand());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmAsync(orderId, "k-resv-fail"));
        Assert.Contains("forced reservation failure", ex.Message);

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        var order = await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId);
        Assert.Equal(SalesOrderStatus.Draft, order.Status);
        Assert.Null((await LoadLinesAsync(orderId)).Single().WarehouseId);
        Assert.Equal(0m, (await LoadBalanceAsync()).Reserved);
    }

    [Fact]
    public async Task SAL_041_Confirm_IdempotentReplay_OneReservation()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 4m);

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-replay");
        await service.ConfirmAsync(orderId, "k-replay");

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        Assert.Equal(1, await inv.Reservations.CountAsync(r => r.SalesOrderId == orderId));
        Assert.Equal(4m, (await LoadBalanceAsync()).Reserved);
    }

    [Fact]
    public async Task SAL_041_ConcurrentConfirms_NeverOverReserve()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderA = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 6m);
        Guid orderB = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 6m);

        using var scopeA = CreateSystemScope();
        using var scopeB = CreateSystemScope();
        var svcA = scopeA.ServiceProvider.GetRequiredService<SalesOrderService>();
        var svcB = scopeB.ServiceProvider.GetRequiredService<SalesOrderService>();
        await Task.WhenAll(svcA.ConfirmAsync(orderA, "k-conc-a"), svcB.ConfirmAsync(orderB, "k-conc-b"));

        StockBalance balance = await LoadBalanceAsync();
        Assert.Equal(10m, balance.Reserved);
        Assert.True(balance.Reserved <= balance.OnHand);

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        Assert.Equal(10m, await inv.Reservations
            .Where(r => r.Status == ReservationStatus.Unpicked)
            .SumAsync(r => r.Qty));
        Assert.Equal(2m, await inv.Backorders
            .Where(b => b.Status == BackorderStatus.Pending)
            .SumAsync(b => b.Qty - b.AllocatedQty));
    }

    [Fact]
    public async Task SAL_042_PartialReservation_BackordersRemainder_StillConfirms()
    {
        await SeedStockAsync(_warehouseId, _locationId, 5m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 8m);

        using var scope = CreateSystemScope();
        await scope.ServiceProvider.GetRequiredService<SalesOrderService>().ConfirmAsync(orderId, "k-partial");

        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        Assert.Equal(SalesOrderStatus.Confirmed,
            (await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId)).Status);

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        var backorder = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderId);
        Assert.Equal(3m, backorder.Qty);
        Assert.Equal(0m, backorder.AllocatedQty);
        Assert.Equal(BackorderStatus.Pending, backorder.Status);
        Assert.Equal(5m, (await LoadBalanceAsync()).Reserved);
    }

    [Fact]
    public async Task SAL_042_CancelLine_ReleasesLineReservationAndCredit()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftLinesAsync(3m, 4m);
        Guid lineToCancel = (await LoadLinesAsync(orderId)).Single(l => l.Qty == 4m).Id;
        Guid lineToKeep = (await LoadLinesAsync(orderId)).Single(l => l.Qty == 3m).Id;

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderId, "k-cl");
        Assert.Equal(7m, (await LoadBalanceAsync()).Reserved);

        await service.CancelLineAsync(orderId, lineToCancel, "k-cl-cancel");

        Assert.Equal(3m, (await LoadBalanceAsync()).Reserved);
        var lines = await LoadLinesAsync(orderId);
        Assert.Single(lines);
        Assert.Equal(lineToKeep, lines[0].Id);

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        var kept = await inv.Reservations.SingleAsync(r => r.SalesOrderLineId == lineToKeep);
        Assert.Equal(ReservationStatus.Unpicked, kept.Status);
        var released = await inv.Reservations.SingleAsync(r => r.SalesOrderLineId == lineToCancel);
        Assert.Equal(ReservationStatus.Released, released.Status);

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        var exposure = await fin.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(30m, exposure.OpenOrderExposure); // 70 reserved − 40 line released
    }

    [Fact]
    public async Task SAL_052_INV_025_Cancel_ReleasesAndReallocatesToOldestBackorder()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderA = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 10m);
        Guid orderB = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 6m);

        using var scope = CreateSystemScope();
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await service.ConfirmAsync(orderA, "k-a");
        await service.ConfirmAsync(orderB, "k-b");

        await using (var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create()))
        {
            var backorderB = await inv.Backorders.SingleAsync(b => b.SalesOrderId == orderB);
            Assert.Equal(BackorderStatus.Pending, backorderB.Status);
            Assert.Equal(6m, backorderB.Qty);
        }

        await service.CancelAsync(orderA, "customer request", "k-cancel-a");

        Assert.Equal(6m, (await LoadBalanceAsync()).Reserved);
        await using var inv2 = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        var allocatedB = await inv2.Backorders.SingleAsync(b => b.SalesOrderId == orderB);
        Assert.Equal(BackorderStatus.Fulfilled, allocatedB.Status);
        Assert.Equal(6m, allocatedB.AllocatedQty);
        Assert.All(
            await inv2.Reservations.Where(r => r.SalesOrderId == orderA).ToListAsync(),
            r => Assert.Equal(ReservationStatus.Released, r.Status));
        Assert.Single(await inv2.Reservations
            .Where(r => r.SalesOrderId == orderB && r.Status == ReservationStatus.Unpicked)
            .ToListAsync());
    }

    [Fact]
    public async Task SEC_12_Confirm_ForeignBranch_DeniedWithNoReservation()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 4m);

        using var scope = _services.CreateScope();
        scope.ServiceProvider.GetRequiredService<BranchScopeHolder>().Scope =
            new RequestBranchScope(new[] { Guid.NewGuid() }, isCompanyWide: false);
        var service = scope.ServiceProvider.GetRequiredService<SalesOrderService>();
        await Assert.ThrowsAsync<BranchNotFoundException>(() => service.ConfirmAsync(orderId, "k-sec12"));

        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        Assert.Empty(await inv.Reservations.ToListAsync());
        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task SAL_041_Confirm_ReservationDisabled_FailsClosed()
    {
        await SeedStockAsync(_warehouseId, _locationId, 10m);
        Guid orderId = await CreateDraftAsync(SystemBranchScope.Create(), billing: Guid.NewGuid(), qty: 4m);

        using var scope = CreateSystemScope();
        var service = BuildServiceWithReservation(scope, new DisabledReservationCommand());
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.ConfirmAsync(orderId, "k-flag-off"));
        Assert.Contains("SAL-041", ex.Message);

        await using var fin = new FinanceDbContext(FinanceOptions(), SystemBranchScope.Create());
        Assert.Empty(await fin.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
        await using var inv = new InventoryDbContext(InventoryOptions(), SystemBranchScope.Create());
        Assert.Empty(await inv.Reservations.ToListAsync());
        await using var sales = new SalesDbContext(SalesOptions(), SystemBranchScope.Create());
        Assert.Equal(SalesOrderStatus.Draft,
            (await sales.SalesOrders.IgnoreQueryFilters().SingleAsync(o => o.Id == orderId)).Status);
    }

    private sealed class ThrowingReservationCommand
        : SupplyForge.Inventory.Contracts.Reservation.IReservationCommand
    {
        public bool IsEnabled => true;

        public Task<SupplyForge.Inventory.Contracts.Reservation.ReservationResultDto> ReserveAsync(
            SupplyForge.Inventory.Contracts.Reservation.ReserveCommand command,
            string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("forced reservation failure (test)");

        public Task ReleaseAsync(
            Guid salesOrderId, string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ReleaseLineAsync(
            Guid salesOrderId, Guid salesOrderLineId, string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ConsumeAsync(
            Guid salesOrderId, string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task<SupplyForge.Inventory.Contracts.Reservation.PickReservationResultDto> PickAsync(
            SupplyForge.Inventory.Contracts.Reservation.PickReservationCommand command,
            string idempotencyKey, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("forced reservation failure (test)");

        public Task ReturnPickedAsync(
            Guid salesOrderId, Guid salesOrderLineId, decimal qty, string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;

        public Task ConsumePickedAsync(
            Guid salesOrderId, Guid salesOrderLineId, decimal qty, Guid dispatchId, string idempotencyKey,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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

    private sealed class ThrowingSequenceService : IDocumentSequenceService
    {
        public Task<string> NextAsync(string scope, string prefix, int padWidth, CancellationToken ct = default) =>
            throw new InvalidOperationException("sequence failure (forced rollback)");
    }
}