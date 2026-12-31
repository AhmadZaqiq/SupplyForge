using Microsoft.EntityFrameworkCore;
using SupplyForge.Procurement;
using SupplyForge.Procurement.Infrastructure;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;

namespace SupplyForge.Procurement.IntegrationTests;

/// <summary>
/// Integration tests for PRC-051 (PO statuses) and PRC-053 (numbered revisions)
/// using a throwaway SQL Server database per test class. Requirement IDs in test
/// names per NFR-051.
/// </summary>
public sealed class PurchaseOrderStatusRevisionIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private ProcurementDbContext _db = null!;
    private PurchaseOrderService _service = null!;

    public PurchaseOrderStatusRevisionIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("ProcPoStatusRev");
    }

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
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task<Guid> CreateDraftPoAsync(string keySuffix)
    {
        Guid warehouseId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        return await _service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                warehouseId, "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "need stock",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            $"key-po-{keySuffix}");
    }

    // ── PRC-051: Status transitions ──────────────────────────────────────

    [Fact]
    public async Task PRC_051_Integration_CreatePurchaseOrder_StatusIsDraft()
    {
        Guid poId = await CreateDraftPoAsync("status-draft");
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Draft, po.Status);
    }

    [Fact]
    public async Task PRC_051_Integration_SendPurchaseOrder_StatusBecomesSent()
    {
        Guid poId = await CreateDraftPoAsync("status-send");
        await _service.SendPurchaseOrderAsync(poId, "key-send-status");
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Sent, po.Status);
        Assert.NotNull(po.SentAt);
    }

    [Fact]
    public async Task PRC_051_Integration_CancelPurchaseOrder_StatusBecomesCancelled()
    {
        Guid poId = await CreateDraftPoAsync("status-cancel");
        await _service.CancelPurchaseOrderAsync(poId, "key-cancel-status");
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Cancelled, po.Status);
    }

    [Fact]
    public async Task PRC_051_Integration_CancelRejectedPurchaseOrder_Throws()
    {
        Guid poId = await CreateDraftPoAsync("status-cancel-rejected");
        await _service.CancelPurchaseOrderAsync(poId, "key-cancel-rej-1");
        // Already cancelled — second cancel should throw
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CancelPurchaseOrderAsync(poId, "key-cancel-rej-2"));
    }

    [Fact]
    public async Task PRC_051_Integration_ReviseExpectedDate_RejectedOnCancelled()
    {
        Guid poId = await CreateDraftPoAsync("status-revise-cancelled");
        await _service.CancelPurchaseOrderAsync(poId, "key-cancel-revise");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReviseExpectedDateAsync(
                new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "test"),
                "key-revise-cancelled"));
    }

    [Fact]
    public async Task PRC_051_Integration_ReviseExpectedDate_RejectedOnClosed()
    {
        // Closed status is terminal — verify the guard rejects Closed POs.
        // We set status directly via EF to simulate a closed PO.
        Guid poId = await CreateDraftPoAsync("status-revise-closed");
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        po.Status = PurchaseOrderStatus.Closed;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReviseExpectedDateAsync(
                new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "test"),
                "key-revise-closed"));
    }

    [Fact]
    public async Task PRC_051_Integration_ReviseExpectedDate_RejectedOnRejected()
    {
        Guid poId = await CreateDraftPoAsync("status-revise-rejected");
        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        po.Status = PurchaseOrderStatus.Rejected;
        await _db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.ReviseExpectedDateAsync(
                new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "test"),
                "key-revise-rejected"));
    }

    [Fact]
    public async Task PRC_051_Integration_ReceivePurchaseOrder_StatusBecomesPartiallyReceived()
    {
        Guid poId = await CreateDraftPoAsync("receive-partial");
        await _service.SendPurchaseOrderAsync(poId, "key-send-receive-partial");

        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == poId);
        var line = po.Lines.First();

        await _service.ReceivePurchaseOrderAsync(
            new ReceivePurchaseOrderCommand(
                poId,
                new List<ReceiveLineInput> { new(line.ProductId, line.OrderedQty / 2m, null) },
                null,
                false),
            "key-receive-partial");

        var received = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, received.Status);
    }

    [Fact]
    public async Task PRC_051_Integration_ReceiveAllLines_StatusBecomesReceived()
    {
        Guid poId = await CreateDraftPoAsync("receive-all");
        await _service.SendPurchaseOrderAsync(poId, "key-send-receive-all");

        var po = await _db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == poId);
        var line = po.Lines.First();

        await _service.ReceivePurchaseOrderAsync(
            new ReceivePurchaseOrderCommand(
                poId,
                new List<ReceiveLineInput> { new(line.ProductId, line.OrderedQty, null) },
                null,
                false),
            "key-receive-all");

        var received = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Received, received.Status);
    }

    [Fact]
    public async Task PRC_051_Integration_CancelSentPurchaseOrder_Rejected()
    {
        Guid poId = await CreateDraftPoAsync("cancel-sent");
        await _service.SendPurchaseOrderAsync(poId, "key-send-cancel-sent");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            _service.CancelPurchaseOrderAsync(poId, "key-cancel-sent"));
    }

    [Fact]
    public async Task PRC_051_Integration_SendPurchaseOrder_IdempotentReplay()
    {
        Guid poId = await CreateDraftPoAsync("send-idem");

        var localOutbox = new FakeOutbox();
        var localIdempotency = new FakeIdempotencyStore();
        var localService = new PurchaseOrderService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            localIdempotency,
            localOutbox,
            new FakeDocumentSequence(),
            new FakeWarehouseBranchResolver(Guid.NewGuid()),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            new FakeSessionFactory());

        await localService.SendPurchaseOrderAsync(poId, "key-send-idem-replay");

        var poBefore = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        DateTimeOffset? sentAtBefore = poBefore.SentAt;
        Assert.NotNull(sentAtBefore);
        Assert.Equal(1, localOutbox.Events.Count(e => e.EventType == "PurchaseOrderSent"));

        // Replay with the same idempotency key — should be a no-op
        await localService.SendPurchaseOrderAsync(poId, "key-send-idem-replay");

        var poAfter = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(sentAtBefore, poAfter.SentAt);
        Assert.Equal(1, localOutbox.Events.Count(e => e.EventType == "PurchaseOrderSent"));
    }

    [Fact]
    public async Task PRC_051_Integration_CancelPurchaseOrder_IdempotentReplay()
    {
        Guid poId = await CreateDraftPoAsync("cancel-idem");

        var localOutbox = new FakeOutbox();
        var localIdempotency = new FakeIdempotencyStore();
        var localService = new PurchaseOrderService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            localIdempotency,
            localOutbox,
            new FakeDocumentSequence(),
            new FakeWarehouseBranchResolver(Guid.NewGuid()),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            new FakeSessionFactory());

        await localService.CancelPurchaseOrderAsync(poId, "key-cancel-idem-replay");

        var poBefore = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Cancelled, poBefore.Status);
        Assert.Equal(1, localOutbox.Events.Count(e => e.EventType == "PurchaseOrderCancelled"));

        // Replay with the same idempotency key — should be a no-op
        await localService.CancelPurchaseOrderAsync(poId, "key-cancel-idem-replay");

        var poAfter = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(PurchaseOrderStatus.Cancelled, poAfter.Status);
        Assert.Equal(1, localOutbox.Events.Count(e => e.EventType == "PurchaseOrderCancelled"));
    }

    [Fact]
    public async Task PRC_051_Integration_SendPurchaseOrder_RejectsForeignBranch()
    {
        Guid targetBranchId = Guid.NewGuid();
        Guid poId = await CreateDraftPoOnBranchAsync(targetBranchId, "foreign");

        var rejectingResolver = new FakeWarehouseBranchResolver(targetBranchId);
        var rejectingGuard = new ForeignBranchRejectingGuard(targetBranchId);

        var foreignService = new PurchaseOrderService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeDocumentSequence(),
            rejectingResolver,
            rejectingGuard,
            new FakeAuditWriter(),
            new FakeSessionFactory());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            foreignService.SendPurchaseOrderAsync(poId, "key-send-foreign"));
    }

    private async Task<Guid> CreateDraftPoOnBranchAsync(Guid branchId, string keySuffix)
    {
        var resolver = new FakeWarehouseBranchResolver(branchId);
        var service = new PurchaseOrderService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeDocumentSequence(),
            resolver,
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            new FakeSessionFactory());

        return await service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "branch po",
                new List<PurchaseOrderLineInput>
                {
                    new(Guid.NewGuid(), 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            $"key-po-branch-{keySuffix}");
    }

    // ── PRC-053: Numbered revisions ──────────────────────────────────────

    [Fact]
    public async Task PRC_053_Integration_SentPo_RevisionIncrementsOnDateChange()
    {
        Guid poId = await CreateDraftPoAsync("rev-sent");
        await _service.SendPurchaseOrderAsync(poId, "key-send-rev");

        var newDate = DateTimeOffset.UtcNow.AddDays(10);
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Supplier delay"),
            "key-revise-sent");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(1, po.RevisionNumber);
        Assert.Equal(newDate.Date, po.ExpectedDate.Date);
    }

    [Fact]
    public async Task PRC_053_Integration_DraftPo_NoRevisionIncrement()
    {
        Guid poId = await CreateDraftPoAsync("rev-draft");
        var newDate = DateTimeOffset.UtcNow.AddDays(10);
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Early change"),
            "key-revise-draft");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(0, po.RevisionNumber);
        Assert.Equal(newDate.Date, po.ExpectedDate.Date);
    }

    [Fact]
    public async Task PRC_053_Integration_MultipleRevisions_IncrementSequentially()
    {
        Guid poId = await CreateDraftPoAsync("rev-multi");
        await _service.SendPurchaseOrderAsync(poId, "key-send-multi");

        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "First"),
            "key-revise-multi-1");
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(15), "Second"),
            "key-revise-multi-2");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(2, po.RevisionNumber);
    }

    [Fact]
    public async Task PRC_053_Integration_RevisionPreservesHistory()
    {
        Guid poId = await CreateDraftPoAsync("rev-history");
        await _service.SendPurchaseOrderAsync(poId, "key-send-hist");

        var oldDate = DateTimeOffset.UtcNow.AddDays(7);
        var newDate = oldDate.AddDays(3);

        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Supplier delay"),
            "key-revise-hist");

        var histories = await _db.PurchaseOrderExpectedDateHistories
            .Where(h => h.PurchaseOrderId == poId)
            .ToListAsync();
        Assert.Single(histories);
        Assert.Equal(oldDate.Date, histories[0].OldExpectedDate!.Value.Date);
        Assert.Equal(newDate.Date, histories[0].NewExpectedDate.Date);
        Assert.Equal("Supplier delay", histories[0].Reason);
    }

    [Fact]
    public async Task PRC_053_Integration_MultipleRevisions_PreservesAllHistory()
    {
        Guid poId = await CreateDraftPoAsync("rev-multi-hist");
        await _service.SendPurchaseOrderAsync(poId, "key-send-mh");

        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(10), "First"),
            "key-revise-mh-1");
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, DateTimeOffset.UtcNow.AddDays(15), "Second"),
            "key-revise-mh-2");

        var histories = await _db.PurchaseOrderExpectedDateHistories
            .Where(h => h.PurchaseOrderId == poId)
            .ToListAsync();
        Assert.Equal(2, histories.Count);
    }

    [Fact]
    public async Task PRC_053_Integration_NoChangeDate_NoRevisionOrHistory()
    {
        Guid poId = await CreateDraftPoAsync("rev-nochange");
        await _service.SendPurchaseOrderAsync(poId, "key-send-nc");

        var poBefore = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        var originalDate = poBefore.ExpectedDate;

        // Revise to same date — should be no-op
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, originalDate, "No change"),
            "key-revise-nc");

        var poAfter = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(0, poAfter.RevisionNumber);
        var historyCount = await _db.PurchaseOrderExpectedDateHistories
            .CountAsync(h => h.PurchaseOrderId == poId);
        Assert.Equal(0, historyCount);
    }

    [Fact]
    public async Task PRC_053_Integration_IdempotentReplay_NoDuplicateRevision()
    {
        Guid poId = await CreateDraftPoAsync("rev-idempotent");
        await _service.SendPurchaseOrderAsync(poId, "key-send-idem");

        var newDate = DateTimeOffset.UtcNow.AddDays(10);
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Idempotent test"),
            "key-revise-idem");

        // Replay with same key — should be no-op
        await _service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(poId, newDate, "Idempotent test"),
            "key-revise-idem");

        var po = await _db.PurchaseOrders.FirstAsync(p => p.Id == poId);
        Assert.Equal(1, po.RevisionNumber);
        var historyCount = await _db.PurchaseOrderExpectedDateHistories
            .CountAsync(h => h.PurchaseOrderId == poId);
        Assert.Equal(1, historyCount);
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

    private sealed class ForeignBranchRejectingGuard : IBranchGuard
    {
        private readonly Guid _rejectedBranchId;

        public ForeignBranchRejectingGuard(Guid rejectedBranchId) => _rejectedBranchId = rejectedBranchId;

        public void RequireAccess(Guid branchId)
        {
            if (branchId == _rejectedBranchId)
            {
                throw new InvalidOperationException(
                    $"Branch {branchId} is not accessible (foreign branch).");
            }
        }

        public bool TryRequireAccess(Guid branchId) => branchId != _rejectedBranchId;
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
