using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for CustomerPaymentService (FIN-030, AR) on real SQL Server
/// throwaway databases. The shared development database is never modified.
/// </summary>
public sealed class CustomerPaymentIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private CustomerPaymentService _service = null!;
    private readonly Guid _branchId = Guid.NewGuid();

    public CustomerPaymentIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinanceCustPay");
    }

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
        await ThrowawayDatabase.CreateAsync(_dbName);
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();
        _service = BuildService(_db);
    }

    public async Task DisposeAsync()
    {
        await _db.DisposeAsync();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task FIN_030_Integration_RecordPayment_PersistsCustomerCredit()
    {
        var customerId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            customerId, _branchId, DateTimeOffset.UtcNow, "Transfer", "REF-INT-1", 750m, "k-int-1");

        var stored = await _db.CustomerPayments.FirstAsync(p => p.Id == payment.Id);
        Assert.Equal(750m, stored.Amount);
        Assert.Equal(750m, stored.UnallocatedAmount);
        Assert.Equal(CustomerPaymentStatus.Recorded, stored.Status);
    }

    [Fact]
    public async Task IDEM_Integration_RecordPayment_SameKey_NoDouble()
    {
        var customerId = Guid.NewGuid();
        // One captured timestamp: two UtcNow evaluations hash differently and
        // the replay would (correctly) surface as PayloadMismatch (IDEM-04).
        var paymentDate = DateTimeOffset.UtcNow;
        var first = await _service.RecordPaymentAsync(
            customerId, _branchId, paymentDate, "Cash", "DUP-INT", 100m, "dup-int");
        var second = await _service.RecordPaymentAsync(
            customerId, _branchId, paymentDate, "Cash", "DUP-INT", 100m, "dup-int");

        Assert.Equal(first.Id, second.Id);
        Assert.Equal(1, await _db.CustomerPayments.CountAsync(p => p.CustomerId == customerId));
    }

    [Fact]
    public async Task FIN_014_Integration_ReversePayment_PersistsReversal()
    {
        var customerId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            customerId, _branchId, DateTimeOffset.UtcNow, "Cash", "REV-INT", 100m, "rev-int");
        await _service.ReversePaymentAsync(payment.Id, "dispute", "agent");

        var stored = await _db.CustomerPayments.FirstAsync(p => p.Id == payment.Id);
        Assert.Equal(CustomerPaymentStatus.Reversed, stored.Status);
        Assert.Equal(1, await _db.CustomerPaymentReversals.CountAsync(r => r.OriginalPaymentId == payment.Id));
    }

    [Fact]
    public async Task IDEM_Integration_RecordPayment_ConcurrentSameKey_ExactlyOneRow()
    {
        // Two concurrent requests with the same scoped key share one idempotency store:
        // exactly one executes; the other waits and replays (IDEM-05). One row is created.
        var customerId = Guid.NewGuid();
        var sharedStore = new IntegrationFakeIdempotencyStore();
        var userId = Guid.NewGuid();
        var db1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var db2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var svc1 = BuildService(db1, sharedStore, userId);
        var svc2 = BuildService(db2, sharedStore, userId);

        var paymentDate = DateTimeOffset.UtcNow;
        var t1 = svc1.RecordPaymentAsync(
            customerId, _branchId, paymentDate, "Cash", "CONC-INT", 100m, "conc-int");
        var t2 = svc2.RecordPaymentAsync(
            customerId, _branchId, paymentDate, "Cash", "CONC-INT", 100m, "conc-int");

        var results = await Task.WhenAll(t1, t2);
        var distinctIds = results.Select(r => r.Id).Distinct().Count();
        Assert.Equal(1, distinctIds);
        Assert.Equal(1, await _db.CustomerPayments.CountAsync(p => p.CustomerId == customerId));

        await db1.DisposeAsync();
        await db2.DisposeAsync();
    }

    private async Task<CustomerInvoice> SeedInvoiceAsync(Guid customerId, decimal total)
    {
        var invoice = new CustomerInvoice
        {
            Id = Guid.NewGuid(),
            InvoiceNumber = $"INV-{Guid.NewGuid():N}"[..20],
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = _branchId,
            CustomerId = customerId,
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            Subtotal = total,
            TotalAmount = total,
            Status = CustomerInvoiceStatus.Issued,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.CustomerInvoices.Add(invoice);
        await _db.SaveChangesAsync();
        return invoice;
    }

    [Fact]
    public async Task FIN_030_Integration_Allocate_FullPayment_PaidAndExposureDecremented()
    {
        var customerId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            customerId, _branchId, DateTimeOffset.UtcNow, "Transfer", "ALLOC-INT-1", 1000m, "alloc-int-1");
        var invoice = await SeedInvoiceAsync(customerId, 400m);
        _db.CustomerCreditExposures.Add(new CustomerCreditExposure
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            OutstandingInvoices = 400m,
            Version = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        await _service.AllocateAsync(payment.Id, [(invoice.Id, 400m)]);

        Assert.Equal(CustomerInvoiceStatus.Paid,
            (await _db.CustomerInvoices.AsNoTracking().SingleAsync(i => i.Id == invoice.Id)).Status);
        Assert.Equal(600m, (await _db.CustomerPayments.AsNoTracking()
            .SingleAsync(p => p.Id == payment.Id)).UnallocatedAmount);
        Assert.Equal(0m, (await _db.CustomerCreditExposures.AsNoTracking()
            .SingleAsync(e => e.CustomerId == customerId)).OutstandingInvoices);
    }

    [Fact]
    public async Task FIN_030_Integration_Allocate_SameKeyReplay_NoDoubleAllocation()
    {
        var customerId = Guid.NewGuid();
        var payment = await _service.RecordPaymentAsync(
            customerId, _branchId, DateTimeOffset.UtcNow, "Transfer", "ALLOC-INT-2", 1000m, "alloc-int-2");
        var invoice = await SeedInvoiceAsync(customerId, 400m);

        var first = await _service.AllocateAsync(payment.Id, [(invoice.Id, 150m)], "alloc-key-1");
        var second = await _service.AllocateAsync(payment.Id, [(invoice.Id, 150m)], "alloc-key-1");

        Assert.Equal(first[0].Id, second[0].Id);
        Assert.Equal(1, await _db.CustomerPaymentAllocations.CountAsync(a => a.PaymentId == payment.Id));
        Assert.Equal(850m, (await _db.CustomerPayments.AsNoTracking()
            .SingleAsync(p => p.Id == payment.Id)).UnallocatedAmount);
    }

    private CustomerPaymentService BuildService(
        FinanceDbContext db,
        IntegrationFakeIdempotencyStore? store = null,
        Guid? userId = null) =>
        new(
            db,
            new IntegrationFakeCurrentUser(userId ?? Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(_branchId),
            new IntegrationFakeAuditWriter(),
            store ?? new IntegrationFakeIdempotencyStore());

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(true);
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-int";
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeBranchGuard(Guid branchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid id) => id == branchId;
        public void RequireAccess(Guid id)
        {
            if (!CanAccess(id))
                throw new InvalidOperationException($"Branch {id} is not accessible.");
        }
        public bool TryRequireAccess(Guid id) => CanAccess(id);
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed, string? Snapshot)> _store = new();
        private readonly object _gate = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_store.TryGetValue(key, out var existing))
                {
                    if (existing.Completed)
                    {
                        if (existing.PayloadHash != payloadHash)
                            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                        return Task.FromResult(
                            new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted, existing.Snapshot));
                    }
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
                }
                _store[key] = (payloadHash, false, null);
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
            }
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_store.ContainsKey(key))
                    _store[key] = (_store[key].PayloadHash, true, responseSnapshotJson);
            }
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _store.Remove(key);
            }
            return Task.CompletedTask;
        }
    }
}