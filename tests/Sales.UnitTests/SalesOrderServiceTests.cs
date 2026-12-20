using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.Sales;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.MasterData.Contracts.Tax;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Infrastructure;
using SupplyForge.Sales.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Sales.UnitTests;

/// <summary>
/// Unit tests for A3 Sales draft creation (SAL-030, SAL-020, SAL-022, SAL-023,
/// FIN-CALC-05/06/09). Pricing is verified tax-exclusive with half-away-from-zero
/// rounding at line time; non-zero discount is rejected (OD-04); the customer
/// and product are resolved through Master Data contracts (MOD-2/SAL-074).
/// </summary>
public sealed class SalesOrderServiceTests
{
    private static readonly Guid Branch = Guid.NewGuid();
    private static readonly Guid Customer = Guid.NewGuid();
    private static readonly Guid Product = Guid.NewGuid();
    private static readonly Guid TaxRate = Guid.NewGuid();

    private static (SalesOrderService Service, SalesDbContext Db) Build(
        ICustomerQuery? customer = null,
        IProductQuery? product = null,
        ITaxRateQuery? tax = null)
    {
        var db = new SalesDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<SalesDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new TestScope(Branch));
        var currentUser = new FakeCurrentUser(Guid.NewGuid());
        var branchGuard = new FakeBranchGuard(Branch);
        var service = new SalesOrderService(
            db,
            currentUser,
            new FakeIdempotencyStore(),
            product ?? new FakeProductQuery(),
            tax ?? new FakeTaxRateQuery(),
            customer ?? new FakeCustomerQuery(),
            branchGuard,
            new FakeAuditWriter(),
            new FakeSessionFactory(),
            new FakeReserveCredit(),
            new FakeReleaseCredit(),
            new FakeSequenceService());
        return (service, db);
    }

    [Fact]
    public async Task SAL_030_CreateDraft_PersistsOrderAndLines()
    {
        var (service, _) = Build();
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, "Net 30", null, "note",
            new[] { new SalesOrderLineInput(Product, 2m, "ea", 0m, TaxRate) });

        var id = await service.CreateDraftAsync(command, "key-1");

        Assert.NotEqual(Guid.Empty, id);
    }

    [Fact]
    public async Task FIN_CALC_06_TaxExclusive_LineMath_RoundsHalfAwayFromZero()
    {
        // 3 × 10.005 = 30.015 → net 30.02 (half away from zero);
        // tax 15% of 30.02 = 4.503 → 4.50; total 34.52.
        var (service, db) = Build();
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 3m, "ea", 0m, TaxRate) });

        var id = await service.CreateDraftAsync(command, "key-math");

        var line = await db.SalesOrderLines.SingleAsync(l => l.SalesOrderId == id);
        Assert.Equal(30.02m, line.NetAmount);
        Assert.Equal(4.50m, line.TaxAmount);
        Assert.Equal(34.52m, line.TotalAmount);
        Assert.Equal(10.005m, line.UnitPrice);
        Assert.Equal(15m, line.TaxRate);
    }

    [Fact]
    public async Task SAL_022_NonZeroDiscount_Rejected()
    {
        var (service, _) = Build();
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 5m, TaxRate) });

        var ex = await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateDraftAsync(command, "key-disc"));
        Assert.Contains("OD-04", ex.Message);
    }

    [Fact]
    public async Task SAL_030_EmptyLines_Rejected()
    {
        var (service, _) = Build();
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            Array.Empty<SalesOrderLineInput>());

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateDraftAsync(command, "key-empty"));
    }

    [Fact]
    public async Task SAL_030_NonPositiveQty_Rejected()
    {
        var (service, _) = Build();
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 0m, "ea", 0m, TaxRate) });

        await Assert.ThrowsAsync<ArgumentException>(
            () => service.CreateDraftAsync(command, "key-qty"));
    }

    [Fact]
    public async Task SAL_001_UnknownCustomer_Rejected()
    {
        var (service, _) = Build(customer: new FakeCustomerQuery(found: false));
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateDraftAsync(command, "key-cust"));
        Assert.Contains("SAL-001", ex.Message);
    }

    [Fact]
    public async Task SAL_020_UnknownProduct_Rejected()
    {
        var (service, _) = Build(product: new FakeProductQuery(found: false));
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateDraftAsync(command, "key-prod"));
        Assert.Contains("SAL-020", ex.Message);
    }

    [Fact]
    public async Task BRN_011_OutOfScopeBranch_Rejected()
    {
        var (service, _) = Build();
        var command = new CreateSalesOrderCommand(
            Guid.NewGuid(), Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });

        await Assert.ThrowsAsync<UnauthorizedAccessException>(
            () => service.CreateDraftAsync(command, "key-branch"));
    }

    [Fact]
    public async Task IDEM_03_SameKeySamePayload_ReplaysWithoutSecondInsert()
    {
        var store = new FakeIdempotencyStore();
        var db = new SalesDbContext(
            new Microsoft.EntityFrameworkCore.DbContextOptionsBuilder<SalesDbContext>()
                .UseInMemoryDatabase(Guid.NewGuid().ToString())
                .Options,
            new TestScope(Branch));
        var service = new SalesOrderService(
            db, new FakeCurrentUser(Guid.NewGuid()), store,
            new FakeProductQuery(), new FakeTaxRateQuery(), new FakeCustomerQuery(),
            new FakeBranchGuard(Branch), new FakeAuditWriter(), new FakeSessionFactory(),
            new FakeReserveCredit(), new FakeReleaseCredit(), new FakeSequenceService());
        var command = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });

        var first = await service.CreateDraftAsync(command, "idem-key");
        var second = await service.CreateDraftAsync(command, "idem-key");

        Assert.Equal(first, second);
        Assert.Equal(1, db.SalesOrders.Count());
    }

    [Fact]
    public async Task SAL_050_UpdateDraftLines_RepricesAndReplacesLines()
    {
        var (service, db) = Build();
        var create = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });
        var id = await service.CreateDraftAsync(create, "k-create");

        await service.UpdateDraftLinesAsync(
            id,
            new[]
            {
                new SalesOrderLineInput(Product, 2m, "ea", 0m, TaxRate),
                new SalesOrderLineInput(Product, 3m, "ea", 0m, TaxRate),
            },
            "k-update");

        var lines = db.SalesOrderLines.Where(l => l.SalesOrderId == id).ToList();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l => Assert.Equal(10.005m, l.UnitPrice));
    }

    [Fact]
    public async Task SAL_050_UpdateDraftLines_NonDraft_Rejected()
    {
        var (service, db) = Build();
        var create = new CreateSalesOrderCommand(
            Branch, Customer, null, null, null, null, null,
            new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) });
        var id = await service.CreateDraftAsync(create, "k-create2");

        var order = db.SalesOrders.Single(o => o.Id == id);
        order.Status = SalesOrderStatus.Confirmed;
        db.SaveChanges();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateDraftLinesAsync(
                id,
                new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) },
                "k-update2"));
    }

    [Fact]
    public async Task SAL_050_UpdateDraftLines_UnknownOrder_Rejected()
    {
        var (service, _) = Build();
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.UpdateDraftLinesAsync(
                Guid.NewGuid(),
                new[] { new SalesOrderLineInput(Product, 1m, "ea", 0m, TaxRate) },
                "k-update3"));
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

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeBranchGuard(Guid branch) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;

        public void RequireAccess(Guid branchId)
        {
            if (branchId != branch)
            {
                throw new UnauthorizedAccessException("branch");
            }
        }

        public bool TryRequireAccess(Guid branchId) => branchId == branch;
    }

    private sealed class FakeProductQuery(bool found = true) : IProductQuery
    {
        public Task<ProductDto?> GetProductAsync(Guid productId, CancellationToken ct = default) =>
            Task.FromResult(found ? new ProductDto(productId, false, 10.005m, "P", "P") : null);
    }

    private sealed class FakeTaxRateQuery(bool found = true) : ITaxRateQuery
    {
        public Task<TaxRateDto?> GetTaxRateAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(found ? new TaxRateDto(id, "T", 15m) : null);
    }

    private sealed class FakeCustomerQuery(bool found = true) : ICustomerQuery
    {
        public Task<CustomerCreditDto?> GetCustomerCreditAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(found ? new CustomerCreditDto(id, 1000m, "Active") : null);

        public Task<CustomerDto?> GetCustomerAsync(Guid id, CancellationToken ct = default) =>
            Task.FromResult(found ? new CustomerDto(id, "C", "Customer", "Active") : null);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default) =>
            Task.CompletedTask;
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted { get; private set; }
        public Task CommitAsync(CancellationToken ct = default)
        {
            IsCompleted = true;
            return Task.CompletedTask;
        }
        public Task RollbackAsync(CancellationToken ct = default)
        {
            IsCompleted = true;
            return Task.CompletedTask;
        }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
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

    private sealed class FakeReserveCredit : IReserveCredit
    {
        public Task<ReservationResultDto> ReserveAsync(
            Guid customerId, Guid salesOrderId, decimal amount, Guid correlationId,
            string idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(new ReservationResultDto(true, amount, 0m, null, "v1"));
    }

    private sealed class FakeReleaseCredit : IReleaseCredit
    {
        public Task<ReleaseResultDto> ReleaseAsync(
            Guid customerId, Guid salesOrderId, decimal amount, Guid correlationId,
            string idempotencyKey, CancellationToken ct = default) =>
            Task.FromResult(new ReleaseResultDto(true, amount, 0m, "v1"));
    }

    private sealed class FakeSequenceService : IDocumentSequenceService
    {
        private int _n;
        public Task<string> NextAsync(string scope, string prefix, int padWidth, CancellationToken ct = default)
        {
            _n++;
            return Task.FromResult(prefix + _n.ToString().PadLeft(padWidth, '0'));
        }
    }
}