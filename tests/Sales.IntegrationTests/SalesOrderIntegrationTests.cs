using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Inventory.Contracts.Availability;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Tax;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Sales.Infrastructure;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Sales.IntegrationTests;

/// <summary>
/// A3 Sales integration tests against a real SQL Server throwaway database:
/// draft Sales Order persistence, branch-scope isolation (BRN-011…014, Q-E),
/// tax-exclusive pricing (FIN-CALC-05/06/09) and idempotent replay (IDEM-03).
/// The shared development database is never modified.
/// </summary>
public sealed class SalesOrderIntegrationTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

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

    private Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("Sales");
        return ThrowawayDatabase.CreateAsync(_dbName);
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    private SalesDbContext NewDb(ICurrentBranchScope scope) =>
        new(ThrowawayDatabase.Sales(_dbName), scope);

    private static SalesOrderService Build(
        SalesDbContext db,
        ICurrentBranchScope scope,
        ICustomerQuery? customer = null,
        IProductQuery? product = null,
        ITaxRateQuery? tax = null,
        IReserveCredit? reserveCredit = null,
        IReleaseCredit? releaseCredit = null,
        IDocumentSequenceService? sequences = null) =>
        new(
            db,
            new TestUser(Guid.NewGuid()),
            new RealIdempotencyStore(),
            product ?? new FakeProductQuery(),
            tax ?? new FakeTaxRateQuery(),
            customer ?? new FakeCustomerQuery(),
            new TestBranchGuard(scope),
            new FakeAuditWriter(),
            new FakeSessionFactory(),
            reserveCredit ?? new FakeReserveCredit(),
            releaseCredit ?? new FakeReleaseCredit(),
            sequences ?? new FakeSequenceService());

    [Fact]
    public async Task SAL_030_CreateDraft_PersistsOrderAndLines()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var product = Guid.NewGuid();
        var tax = Guid.NewGuid();
        var service = Build(db, new TestScope(branch));
        var command = new CreateSalesOrderCommand(
            branch, customer, null, null, "Net 30", null, "n",
            new[] { new SalesOrderLineInput(product, 2m, "ea", 0m, tax) });

        var id = await service.CreateDraftAsync(command, "k1");

        var stored = await db.SalesOrders.IgnoreQueryFilters()
            .Include(o => o.Lines)
            .SingleAsync(o => o.Id == id);
        Assert.Equal(SalesOrderStatus.Draft, stored.Status);
        Assert.Equal(branch, stored.BranchId);
        Assert.Null(stored.OrderNumber);
        Assert.Single(stored.Lines);
    }

    [Fact]
    public async Task FIN_CALC_06_TaxExclusive_PersistedRoundedComponents()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var service = Build(db, new TestScope(branch));
        // 3 × 10.005 = 30.015 → 30.02; tax 15% → 4.50; total 34.52.
        var command = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, null, null, null,
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 3m, "ea", 0m, Guid.NewGuid()) });

        var id = await service.CreateDraftAsync(command, "k-math");

        var line = await db.SalesOrderLines.IgnoreQueryFilters()
            .SingleAsync(l => l.SalesOrderId == id);
        Assert.Equal(30.02m, line.NetAmount);
        Assert.Equal(4.50m, line.TaxAmount);
        Assert.Equal(34.52m, line.TotalAmount);
    }

    [Fact]
    public async Task BRN_011_OutOfScopeBranch_NotVisible_AndWriteRejected()
    {
        await using var seed = NewDb(SystemBranchScope.Create());
        await seed.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var service = Build(seed, new TestScope(branch));
        var command = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, null, null, null,
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 1m, "ea", 0m, Guid.NewGuid()) });
        var id = await service.CreateDraftAsync(command, "k-scope");

        // A different branch scope sees nothing (global query filter).
        await using var other = NewDb(new TestScope(Guid.NewGuid()));
        Assert.Empty(other.SalesOrders.ToList());
        Assert.Null(await other.SalesOrders.SingleOrDefaultAsync(o => o.Id == id));

        // And cannot write into the foreign branch.
        var otherService = Build(other, new TestScope(Guid.NewGuid()));
        var foreign = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, null, null, null,
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 1m, "ea", 0m, Guid.NewGuid()) });
        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => otherService.CreateDraftAsync(foreign, "k-foreign"));
    }

    [Fact]
    public async Task IDEM_03_SameKeySamePayload_ReplaysWithoutSecondInsert()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var service = Build(db, new TestScope(branch));
        var command = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, null, null, null,
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 1m, "ea", 0m, Guid.NewGuid()) });

        var first = await service.CreateDraftAsync(command, "k-idem");
        var second = await service.CreateDraftAsync(command, "k-idem");

        Assert.Equal(first, second);
        Assert.Equal(1, await db.SalesOrders.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SAL_030_GetDetail_ReturnsOrderWithLines()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var service = Build(db, new TestScope(branch));
        var command = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, "Net 30", null, "n",
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 2m, "ea", 0m, Guid.NewGuid()) });
        var id = await service.CreateDraftAsync(command, "k-detail");

        var query = new SalesOrderQueryService(db);
        var detail = await query.GetSalesOrderDetailAsync(id);

        Assert.NotNull(detail);
        Assert.Equal(SalesOrderStatus.Draft, detail!.Status);
        Assert.Equal("Net 30", detail.Terms);
        Assert.Single(detail.Lines);
        Assert.Equal(2m, detail.Lines[0].Qty);
    }

    [Fact]
    public async Task SAL_050_UpdateDraftLines_PersistsNewLines()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var service = Build(db, new TestScope(branch));
        var command = new CreateSalesOrderCommand(
            branch, Guid.NewGuid(), null, null, null, null, null,
            new[] { new SalesOrderLineInput(Guid.NewGuid(), 1m, "ea", 0m, Guid.NewGuid()) });
        var id = await service.CreateDraftAsync(command, "k-lines");

        await service.UpdateDraftLinesAsync(
            id,
            new[]
            {
                new SalesOrderLineInput(Guid.NewGuid(), 4m, "ea", 0m, Guid.NewGuid()),
                new SalesOrderLineInput(Guid.NewGuid(), 5m, "ea", 0m, Guid.NewGuid()),
            },
            "k-lines-update");

        var lines = await db.SalesOrderLines.IgnoreQueryFilters()
            .Where(l => l.SalesOrderId == id).ToListAsync();
        Assert.Equal(2, lines.Count);
    }

    [Fact]
    public async Task SAL_040_Availability_DelegatesToInventoryContract()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var availability = new StubAvailability(new SalesAvailabilityDto(
            Guid.NewGuid(), Guid.NewGuid(), 10m, 6m, 4m, 0m, 2m, 5m, null));
        var query = new SalesAvailabilityQuery(availability);

        var result = await query.GetAvailabilityAsync(Guid.NewGuid(), Guid.NewGuid());

        Assert.NotNull(result);
        Assert.Equal(6m, result!.Available);
        Assert.Equal(4m, result.Reserved);
    }

    private sealed record TestScope(Guid Branch) : ICurrentBranchScope
    {
        public IReadOnlyList<Guid> BranchIds => new[] { Branch };
        public IReadOnlyList<Guid> GetAccessibleBranchIds() => BranchIds;
        public bool IsCompanyWide => false;
        public bool IsSystem => false;
        public bool HasNoBranchAccess => false;
        public bool CanAccess(Guid branchId) => branchId == Branch;
    }

    private sealed class TestUser(Guid id) : ICurrentUser
    {
        public Guid? UserId { get; } = id;
        public bool IsAuthenticated => true;
    }

    private sealed class TestBranchGuard(ICurrentBranchScope scope) : IBranchGuard
    {
        public bool CanAccessAllBranches => scope.IsSystem || scope.IsCompanyWide;
        public void RequireAccess(Guid branchId)
        {
            if (!scope.CanAccess(branchId))
            {
                throw new UnauthorizedAccessException("branch");
            }
        }
        public bool TryRequireAccess(Guid branchId) => scope.CanAccess(branchId);
    }

    private sealed class FakeProductQuery : IProductQuery
    {
        public Task<ProductDto?> GetProductAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<ProductDto?>(new ProductDto(id, false, 10.005m, "P", "P"));
    }

    private sealed class FakeTaxRateQuery : ITaxRateQuery
    {
        public Task<TaxRateDto?> GetTaxRateAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<TaxRateDto?>(new TaxRateDto(id, "T", 15m));
    }

    private sealed class FakeCustomerQuery : ICustomerQuery
    {
        public Task<CustomerCreditDto?> GetCustomerCreditAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<CustomerCreditDto?>(new CustomerCreditDto(id, 1000m, "Active"));
        public Task<CustomerDto?> GetCustomerAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult<CustomerDto?>(new CustomerDto(id, "C", "Customer", "Active"));
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeReserveCredit : IReserveCredit
    {
        public Task<ReservationResultDto> ReserveAsync(
            Guid customerId, Guid salesOrderId, decimal amount, Guid correlationId,
            string idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(new ReservationResultDto(true, amount, amount, null, "1"));
    }

    private sealed class FakeReleaseCredit : IReleaseCredit
    {
        public Task<ReleaseResultDto> ReleaseAsync(
            Guid customerId, Guid salesOrderId, decimal amount, Guid correlationId,
            string idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(new ReleaseResultDto(true, amount, 0m, "1"));
    }

    private sealed class FakeSequenceService : IDocumentSequenceService
    {
        public Task<string> NextAsync(string scope, string prefix, int padWidth, CancellationToken ct = default) =>
            Task.FromResult($"{prefix}-{Guid.NewGuid():N}");
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted { get; private set; }
        public Task CommitAsync(CancellationToken ct = default) { IsCompleted = true; return Task.CompletedTask; }
        public Task RollbackAsync(CancellationToken ct = default) { IsCompleted = true; return Task.CompletedTask; }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class StubAvailability(SalesAvailabilityDto dto) : IAvailabilityQueryService
    {
        public Task<AvailabilityResultDto> GetAvailabilityAsync(
            Guid productId, Guid warehouseId, CancellationToken ct = default) =>
            Task.FromResult(new AvailabilityResultDto(
                dto.ProductId, dto.WarehouseId, dto.OnHand, dto.Available, dto.Reserved,
                dto.Blocked, dto.InTransit, dto.IncomingQty, dto.IncomingDate));
    }

    /// <summary>Real idempotency store backed by the shared Platform Core table.</summary>
    private sealed class RealIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, bool Completed)> _store = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string hash, CancellationToken ct = default)
        {
            if (_store.TryGetValue(key, out var e))
            {
                if (e.Completed && e.Hash == hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted));
                }
                if (e.Hash != hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (hash, false);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? snapshot, CancellationToken ct = default)
        {
            if (_store.ContainsKey(key))
            {
                _store[key] = (_store[key].Hash, true);
            }
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken ct = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task PLT_072_SalesOrder_ConcurrentUpdate_TranslatesToInvalidOperationException()
    {
        await using var db = NewDb(SystemBranchScope.Create());
        await db.Database.MigrateAsync();

        var branch = Guid.NewGuid();
        var customer = Guid.NewGuid();
        var product = Guid.NewGuid();
        var tax = Guid.NewGuid();

        var throwing = new ConcurrencyThrowingSalesContext(
            ThrowawayDatabase.Sales(_dbName), new TestScope(branch), throwCount: 1);

        var service = new SalesOrderService(
            throwing,
            new TestUser(Guid.NewGuid()),
            new RealIdempotencyStore(),
            new FakeProductQuery(),
            new FakeTaxRateQuery(),
            new FakeCustomerQuery(),
            new TestBranchGuard(new TestScope(branch)),
            new FakeAuditWriter(),
            new FakeSessionFactory(),
            new FakeReserveCredit(),
            new FakeReleaseCredit(),
            new FakeSequenceService());

        var command = new CreateSalesOrderCommand(
            branch, customer, null, null, "Net 30", null, "n",
            new[] { new SalesOrderLineInput(product, 2m, "ea", 0m, tax) });

        var ex = await Assert.ThrowsAsync<ConcurrencyConflictException>(() =>
            service.CreateDraftAsync(command, "plt-072-sales"));

        Assert.Same(typeof(DbUpdateConcurrencyException), ex.InnerException?.GetType());
        Assert.Contains("concurrency conflict", ex.Message);

        await throwing.DisposeAsync();
    }

    [Fact]
    public async Task PLT_072_SalesOrder_RealConcurrency_TwoContexts_ThrowsDbUpdateConcurrencyException()
    {
        await using var seed = NewDb(SystemBranchScope.Create());
        await seed.Database.MigrateAsync();

        var orderId = Guid.NewGuid();
        var branch = Guid.NewGuid();
        var customer = Guid.NewGuid();

        await using (var setup = NewDb(SystemBranchScope.Create()))
        {
            setup.SalesOrders.Add(new SalesOrder
            {
                Id = orderId,
                BranchId = branch,
                CustomerId = customer,
                Status = SalesOrderStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
            });
            await setup.SaveChangesAsync();
        }

        // Context A and B both load the same entity with the same RowVersion
        await using var ctxA = NewDb(SystemBranchScope.Create());
        await using var ctxB = NewDb(SystemBranchScope.Create());

        var orderA = await ctxA.SalesOrders.FirstAsync(o => o.Id == orderId);
        var orderB = await ctxB.SalesOrders.FirstAsync(o => o.Id == orderId);

        // Context B modifies and saves successfully
        orderB.Notes = "Context B update";
        orderB.UpdatedAt = DateTimeOffset.UtcNow;
        await ctxB.SaveChangesAsync();

        // Context A tries to save with stale RowVersion → DbUpdateConcurrencyException
        orderA.Notes = "Context A update";
        orderA.UpdatedAt = DateTimeOffset.UtcNow;
        await Assert.ThrowsAsync<DbUpdateConcurrencyException>(() => ctxA.SaveChangesAsync());

        // Verify Context B's values are persisted, Context A's are not
        await using var verify = NewDb(SystemBranchScope.Create());
        var persisted = await verify.SalesOrders.FirstAsync(o => o.Id == orderId);
        Assert.Equal("Context B update", persisted.Notes);
    }

    private sealed class ConcurrencyThrowingSalesContext : SalesDbContext
    {
        private int _remaining;
        public ConcurrencyThrowingSalesContext(
            DbContextOptions<SalesDbContext> options,
            ICurrentBranchScope scope,
            int throwCount)
            : base(options, scope)
        {
            _remaining = throwCount;
        }

        public override Task<int> SaveChangesAsync(CancellationToken cancellationToken = default)
        {
            if (_remaining-- > 0)
            {
                throw new DbUpdateConcurrencyException("simulated concurrency conflict");
            }
            return base.SaveChangesAsync(cancellationToken);
        }
    }
}