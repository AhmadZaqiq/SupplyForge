using Microsoft.EntityFrameworkCore;
using SupplyForge.MasterData.Contracts.Warehouse;
using SupplyForge.Procurement.Contracts.Comparison;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement;
using SupplyForge.Procurement.Infrastructure;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Procurement.IntegrationTests;

/// <summary>
/// Integration tests for Purchase Order expected date revision (PRC-057) using
/// a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class PurchaseOrderExpectedDateIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private ProcurementDbContext _db = null!;
    private PurchaseOrderService _service = null!;
    private RfqService _rfqService = null!;
    private QuoteService _quoteService = null!;
    private QuoteComparisonService _comparisonService = null!;

    public PurchaseOrderExpectedDateIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("ProcPoRevise");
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
        var options = new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", ProcurementDbContext.Schema))
            .Options;
        _db = new ProcurementDbContext(options, SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var idempotency = new FakeIdempotencyStore();
        var outbox = new FakeOutbox();
        var sequences = new FakeDocumentSequence();
        var audit = new FakeAuditWriter();
        var sessionFactory = new FakeSessionFactory();
        var branchGuard = new FakeBranchGuard();

        _service = new PurchaseOrderService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            sequences,
            resolver,
            branchGuard,
            audit,
            sessionFactory);

        _rfqService = new RfqService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            sequences,
            resolver,
            branchGuard,
            audit,
            sessionFactory);

        _quoteService = new QuoteService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            audit,
            sessionFactory,
            branchGuard);

        _comparisonService = new QuoteComparisonService(_db, branchGuard);
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task PRC_057_Integration_ReviseExpectedDate_RecordsHistory_IncrementsRevision()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        Guid poId = await _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "need stock",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-po-revise-int-1");

        await _service.SendPurchaseOrderAsync(poId, "key-send-po-revise-int-1");

        var oldDate = DateTimeOffset.UtcNow.AddDays(7);
        var newDate = oldDate.AddDays(3);

        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Supplier delay"),
            "key-revise-expected-date-int-1");

        // Verify PO expected date updated and revision incremented
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(newDate.Date, po.ExpectedDate.Date);
        Assert.Equal(1, po.RevisionNumber);

        // Verify history record
        var history = await _db.PurchaseOrderExpectedDateHistories.FirstAsync(h => h.PurchaseOrderId == poId);
        Assert.Equal(oldDate.Date, history.OldExpectedDate!.Value.Date);
        Assert.Equal(newDate.Date, history.NewExpectedDate.Date);
        Assert.Equal("Supplier delay", history.Reason);
        Assert.NotNull(history.ChangedByUserId);
    }

    [Fact]
    public async Task PRC_057_Integration_ReviseExpectedDate_Draft_NoRevisionIncrement()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        Guid poId = await _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "need stock",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-po-revise-int-2");

        var newDate = DateTimeOffset.UtcNow.AddDays(10);
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Supplier delay"),
            "key-revise-expected-date-int-2");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(newDate.Date, po.ExpectedDate.Date);
        Assert.Equal(0, po.RevisionNumber); // Draft PO not sent, no revision increment

        var history = await _db.PurchaseOrderExpectedDateHistories.FirstAsync(h => h.PurchaseOrderId == poId);
        Assert.NotNull(history.OldExpectedDate);
    }

    [Fact]
    public async Task PRC_057_Integration_ReviseExpectedDate_RejectsCancelled()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        Guid poId = await _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "need stock",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-po-revise-int-3");

        await _service.CancelPurchaseOrderAsync(poId, "key-cancel-po-revise-int-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "Supplier delay"),
            "key-revise-expected-date-int-3"));
    }

    [Fact]
    public async Task PRC_030_Integration_CompareQuotes_ReturnsAllQuotes_SideBySide()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        Guid rfqId = await _rfqService.CreateRfqAsync(
            new CreateRfqCommand(
                warehouseId, null, DateTimeOffset.UtcNow.AddDays(7), "compare rfq",
                new List<RfqLineInput>
                {
                    new(productId, 10m, "EA", null),
                }),
            "key-compare-int-1");

        await _rfqService.SendRfqAsync(rfqId, "key-compare-send-int-1");

        Guid q1 = await _quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(productId, 5m, "EA") }), "key-compare-q1-int");
        Guid q2 = await _quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 8m, 5m, 5, DateTimeOffset.UtcNow.AddDays(10), "t2",
                new List<QuoteLineInput> { new(productId, 5m, "EA") }), "key-compare-q2-int");

        IReadOnlyList<QuoteComparisonDto> result = await _comparisonService.CompareQuotesAsync(rfqId);

        Assert.Equal(2, result.Count);
        Assert.Equal(8m, result[0].Price);
        Assert.Equal(10m, result[1].Price);
        Assert.Equal(q2, result[0].QuoteId);
        Assert.Equal(q1, result[1].QuoteId);
        Assert.False(result[0].IsAccepted);
        Assert.False(result[1].IsAccepted);
    }

    [Fact]
    public async Task PRC_030_Integration_CompareQuotes_RejectsUnknownRfq()
    {
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _comparisonService.CompareQuotesAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task PRC_023_Integration_DirectPo_BelowThreshold_Allowed()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        // 10 qty × 100 price + 0 tax = 1000 < 5000 threshold
        Guid poId = await _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "direct below threshold",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-direct-po-below-int-1");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Draft, po.Status);
        Assert.Equal("direct", po.Source);
    }

    [Fact]
    public async Task PRC_023_Integration_DirectPo_AboveThreshold_Rejected()
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();

        // 60 qty × 100 price + 0 tax = 6000 > 5000 threshold
        await Assert.ThrowsAsync<InvalidOperationException>(() => _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "direct above threshold",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 60m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-direct-po-above-int-1"));
    }

    #region Fakes

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-1";
    }

    private sealed class FakeWarehouseBranchResolver(Guid? branchId) : MasterData.Contracts.Warehouse.IWarehouseBranchResolver
    {
        public Guid? BranchId { get; } = branchId;

        public Task<Guid?> GetBranchIdAsync(Guid warehouseId, CancellationToken cancellationToken = default) =>
            Task.FromResult(BranchId);
    }

    private sealed class FakeBranchGuard : IBranchGuard
    {
        public void RequireAccess(Guid branchId) { }
        public bool TryRequireAccess(Guid branchId) => true;
        public bool CanAccessAllBranches => false;
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string payloadHash, CancellationToken cancellationToken = default)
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

        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _rows.Remove(key);
            return Task.CompletedTask;
        }
    }

    private sealed record OutboxEvent(string EventType, string PayloadJson, int Version, string? BranchId);

    private sealed class FakeOutbox : IOutbox
    {
        public List<OutboxEvent> Events { get; } = new();

        public Task EnqueueAsync(
            string eventType, string payloadJson, int version, string? correlationId,
            Guid? causationId = null, string? branchId = null, CancellationToken cancellationToken = default)
        {
            Events.Add(new OutboxEvent(eventType, payloadJson, version, branchId));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeDocumentSequence : IDocumentSequenceService
    {
        private int _next = 1;

        public Task<string> NextAsync(string scope, string prefix, int padWidth, CancellationToken cancellationToken = default)
        {
            string value = prefix + (_next++).ToString().PadLeft(padWidth, '0');
            return Task.FromResult(value);
        }
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Actions { get; } = new();

        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType, string? entityId,
            string? branchId, string? detailsJson, CancellationToken cancellationToken = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new FakeSession());
    }

    private sealed class FakeSession : IDbSession
    {
        public bool IsCompleted => true;

        public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;

        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }

    #endregion
}
