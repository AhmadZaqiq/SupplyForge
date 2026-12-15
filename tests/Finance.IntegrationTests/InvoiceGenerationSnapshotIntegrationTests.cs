using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Contracts.InvoiceGeneration;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for FIN-020 INC2 dispatch snapshot capture
/// (<c>CreateFromDispatchAsync</c> with snapshot lines, incl. the D4 legacy
/// path). Uses a throwaway SQL Server database per test class — the shared
/// development database is never modified. Requirement IDs are included in
/// every test name (NFR-051).
/// </summary>
public sealed class InvoiceGenerationSnapshotIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;

    public InvoiceGenerationSnapshotIntegrationTests()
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

    private InvoiceGenerationService BuildService(Guid branchId) => new(
        _db,
        new IntegrationFakeCurrentUser(Guid.NewGuid()),
        new IntegrationFakePermissionResolver(),
        new IntegrationFakeCorrelationIdProvider(),
        new IntegrationFakeIdempotencyStore(),
        new IntegrationFakeOutbox(),
        new IntegrationFakeSessionFactory(),
        new IntegrationFakeBranchGuard(branchId),
        new IntegrationFakeAuditWriter());

    private static DispatchLineSnapshot Line(Guid salesOrderLineId, decimal qty) =>
        new(salesOrderLineId, Guid.NewGuid(), qty, 25m, 0m, 8m);

    [Fact]
    public async Task FIN_020_Snapshot_PersistsOnlyDispatchedLines()
    {
        var branchId = Guid.NewGuid();
        var service = BuildService(branchId);
        var dispatchId = Guid.NewGuid();
        var line1 = Guid.NewGuid();
        var line2 = Guid.NewGuid();

        var id = await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid(),
            [Line(line1, 3m), Line(line2, 2m)]);

        var lines = await _db.InvoiceGenerationLines.AsNoTracking()
            .Where(l => l.InvoiceGenerationId == id)
            .OrderBy(l => l.SalesOrderLineId)
            .ToListAsync();
        Assert.Equal(2, lines.Count);
        Assert.All(lines, l =>
        {
            Assert.Equal(25m, l.UnitPrice);
            Assert.Equal(0m, l.Discount);
            Assert.Equal(8m, l.TaxRate);
        });
        Assert.Contains(lines, l => l.SalesOrderLineId == line1 && l.Qty == 3m);
        Assert.Contains(lines, l => l.SalesOrderLineId == line2 && l.Qty == 2m);
    }

    [Fact]
    public async Task FIN_020b_Integration_PartialDispatch_SnapshotQtyIsDispatchedQtyOnly()
    {
        var branchId = Guid.NewGuid();
        var service = BuildService(branchId);
        var dispatchedLineId = Guid.NewGuid();
        var undispatchedLineId = Guid.NewGuid();

        // Partial dispatch: only one of the SO lines was dispatched (qty 2 of
        // an SO line qty of 5); the event/snapshot carries only that line.
        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(),
            [Line(dispatchedLineId, 2m)]);

        var lines = await _db.InvoiceGenerationLines.AsNoTracking()
            .Where(l => l.InvoiceGenerationId == id)
            .ToListAsync();
        var line = Assert.Single(lines);
        Assert.Equal(dispatchedLineId, line.SalesOrderLineId);
        Assert.Equal(2m, line.Qty);
        Assert.DoesNotContain(lines, l => l.SalesOrderLineId == undispatchedLineId);
    }

    [Fact]
    public async Task FIN_020a_CreateFromDispatch_Redelivery_DoesNotDuplicateSnapshot()
    {
        var branchId = Guid.NewGuid();
        var service = BuildService(branchId);
        var dispatchId = Guid.NewGuid();
        var salesOrderId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        DispatchLineSnapshot[] snapshot = [Line(Guid.NewGuid(), 1m)];

        var first = await service.CreateFromDispatchAsync(
            dispatchId, salesOrderId, branchId, customerId, snapshot);
        var second = await service.CreateFromDispatchAsync(
            dispatchId, salesOrderId, branchId, customerId, snapshot);

        Assert.Equal(first, second);
        Assert.Equal(1, await _db.InvoiceGenerationLines
            .CountAsync(l => l.InvoiceGenerationId == first));
    }

    [Fact]
    public async Task FIN_020_LegacyEventWithoutLines_CreatesRowWithoutSnapshot_NoConsumerFailure()
    {
        var branchId = Guid.NewGuid();
        var service = BuildService(branchId);

        // D4 condition: a pre-enrichment event forwards a null snapshot; the
        // generation row is created with no snapshot lines and no exception
        // escapes to the consumer. INC3 leaves such rows AwaitingInvoice.
        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid(), null);

        var generation = await _db.InvoiceGenerations.AsNoTracking()
            .SingleAsync(g => g.Id == id);
        Assert.Equal(InvoiceGenerationStatus.NotStarted, generation.Status);
        Assert.Equal(0, await _db.InvoiceGenerationLines
            .CountAsync(l => l.InvoiceGenerationId == id));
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
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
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
                    existing.Status == "Completed" ? IdempotencyClaimStatus.AlreadyCompleted : IdempotencyClaimStatus.InProgress));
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
