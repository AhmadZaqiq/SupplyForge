using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.Credit;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for FIN-020 INC3 invoice creation from the dispatch
/// snapshot (concurrent Process, redelivery after failure). Uses a
/// throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test
/// name (NFR-051).
/// </summary>
public sealed class InvoiceGenerationInc3IntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;

    public InvoiceGenerationInc3IntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Finance");
    }

    public async Task InitializeAsync()
    {
        try
        {
            await ThrowawayDatabase.CreateAsync(_dbName);
            _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
            await _db.Database.MigrateAsync();
        }
        catch
        {
            await ThrowawayDatabase.CleanupAfterFailedInitializeAsync(_dbName);
            throw;
        }
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private FinanceDbContext NewContext() =>
        new(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());

    private static InvoiceGenerationService BuildService(
        FinanceDbContext db, Guid branchId, FakeDocumentSequences sequences) => new(
        db,
        new IntegrationFakeCurrentUser(Guid.NewGuid()),
        new IntegrationFakePermissionResolver(),
        new IntegrationFakeCorrelationIdProvider(),
        new IntegrationFakeIdempotencyStore(),
        new IntegrationFakeOutbox(),
        new IntegrationFakeSessionFactory(),
        new IntegrationFakeBranchGuard(branchId),
        new IntegrationFakeAuditWriter(),
        sequences,
        new FakeReleaseCredit(),
        new FakeCustomerQuery());

    private static DispatchLineSnapshot Line(Guid salesOrderLineId) =>
        new(salesOrderLineId, Guid.NewGuid(), 1m, 10m, 0m, 0m,
            SalesOrderQty: 1m, SalesOrderNetAmount: 10m, SalesOrderTaxAmount: 0m, SalesOrderTotalAmount: 10m);

    private static readonly DateTimeOffset DispatchedAt =
        new(2026, 12, 1, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public async Task FIN_028_ConcurrentProcess_ExactlyOneInvoice()
    {
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var seedService = BuildService(_db, branchId, new FakeDocumentSequences());
        var generationId = await seedService.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid(),
            [Line(Guid.NewGuid())], DispatchedAt);

        await using var db1 = NewContext();
        await using var db2 = NewContext();
        var svc1 = BuildService(db1, branchId, new FakeDocumentSequences());
        var svc2 = BuildService(db2, branchId, new FakeDocumentSequences());

        var errors = new System.Collections.Concurrent.ConcurrentBag<string>();

        async Task<bool> TryProcess(InvoiceGenerationService svc)
        {
            try
            {
                await svc.ProcessGenerationAsync(generationId);
                return true;
            }
            catch (Exception ex)
            {
                errors.Add($"{ex.GetType().Name}: {ex.Message}");
                return false;
            }
        }

        await Task.WhenAll(TryProcess(svc1), TryProcess(svc2));

        var invoiceCount = await _db.CustomerInvoices
            .CountAsync(i => i.DispatchId == dispatchId);
        Assert.True(invoiceCount == 1,
            $"expected exactly 1 invoice, got {invoiceCount}; process errors: {string.Join(" | ", errors)}");
    }

    [Fact]
    public async Task FIN_036_ConsumerRedelivery_AfterFailure_RetriesGeneration()
    {
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var failing = BuildService(_db, branchId,
            new FakeDocumentSequences { ThrowOnNext = true });
        var generationId = await failing.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid(),
            [Line(Guid.NewGuid())], DispatchedAt);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            failing.ProcessGenerationAsync(generationId));

        var generation = await _db.InvoiceGenerations.AsNoTracking()
            .SingleAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Failed, generation.Status);
        Assert.Equal(0, await _db.CustomerInvoices
            .CountAsync(i => i.DispatchId == dispatchId));

        // Redelivery: a fresh consumer invocation processes the same
        // generation again and succeeds.
        await using var db2 = NewContext();
        var retry = BuildService(db2, branchId, new FakeDocumentSequences());
        await retry.ProcessGenerationAsync(generationId);

        Assert.Equal(1, await _db.CustomerInvoices
            .CountAsync(i => i.DispatchId == dispatchId));
        var succeeded = await _db.InvoiceGenerations.AsNoTracking()
            .SingleAsync(g => g.Id == generationId);
        Assert.Equal(InvoiceGenerationStatus.Succeeded, succeeded.Status);
        Assert.NotNull(succeeded.CustomerInvoiceId);
    }

    private sealed class FakeDocumentSequences : IDocumentSequenceService
    {
        private int _counter;

        public bool ThrowOnNext { get; set; }

        public Task<string> NextAsync(
            string scope, string prefix, int padWidth, CancellationToken cancellationToken = default)
        {
            if (ThrowOnNext)
            {
                throw new InvalidOperationException("Sequence allocation failed (test).");
            }

            _counter++;
            return Task.FromResult($"{prefix}-{_counter.ToString().PadLeft(padWidth, '0')}");
        }
    }

    private sealed class FakeReleaseCredit : IReleaseCredit
    {
        public Task<ReleaseResultDto> ReleaseAsync(
            Guid customerId, Guid salesOrderId, decimal amount,
            Guid correlationId, string idempotencyKey, CancellationToken cancellationToken = default) =>
            Task.FromResult(new ReleaseResultDto(true, amount, 0m, "1"));
    }

    private sealed class FakeCustomerQuery : ICustomerQuery
    {
        public Task<CustomerCreditDto?> GetCustomerCreditAsync(
            Guid customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerCreditDto?>(new CustomerCreditDto(customerId, 100000m, "Active"));

        public Task<CustomerDto?> GetCustomerAsync(
            Guid customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerDto?>(new CustomerDto(customerId, "CUST-1", "Customer", "Active"));
    }

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class IntegrationFakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;

        public bool CanAccess(Guid branchId) => branchId == accessibleBranchId;

        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
            {
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
            }
        }

        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;

        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimWithRetentionAsync(
            string key, string payloadHash, TimeSpan retention, CancellationToken cancellationToken = default) =>
            TryClaimAsync(key, payloadHash, cancellationToken);

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_rows.TryGetValue(key, out var existing))
            {
                if (existing.Hash != payloadHash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }

                return Task.FromResult(new IdempotencyClaimResult(
                    existing.Status == "Completed"
                        ? IdempotencyClaimStatus.AlreadyCompleted
                        : IdempotencyClaimStatus.InProgress));
            }

            _rows[key] = (payloadHash, "InProgress");
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? responseReference, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeOutbox : IOutbox
    {
        public Task EnqueueAsync(
            string eventType, string payloadJson, int version,
            string? correlationId, Guid? causationId = null,
            string? branchId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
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

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }
}
