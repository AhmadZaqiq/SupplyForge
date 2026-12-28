using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Domain;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Infrastructure;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Procurement.UnitTests;

/// <summary>
/// Unit tests for the Purchase Requisition command service (PRC-001, PRC-002).
/// Uses the EF InMemory provider plus lightweight fakes for the ports so the
/// validation and lifecycle-transition rules are exercised without SQL Server.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class RequisitionTests
{
    private static ProcurementDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseInMemoryDatabase($"procurement-{Guid.NewGuid():N}")
            .Options;
        return new ProcurementDbContext(options, SystemBranchScope.Create());
    }

    private static RequisitionCommandService BuildService(
        ProcurementDbContext db,
        FakeWarehouseBranchResolver resolver,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeDocumentSequence sequences,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        IPermissionResolver? permissionResolver = null)
    {
        permissionResolver ??= new FakePermissionResolver(grant: true);
        return new RequisitionCommandService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            sequences,
            resolver,
            new FakeBranchGuard(),
            permissionResolver,
            audit,
            sessionFactory);
    }

    [Fact]
    public async Task PRC_001_CreateRequisition_DraftStatus_ValidLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await service.CreateRequisitionAsync(
            new CreateRequisitionCommand(
                Guid.NewGuid(),
                "Need parts",
                new List<RequisitionLineInput>
                {
                    new(Guid.NewGuid(), 5m, "EA", null),
                    new(Guid.NewGuid(), 2.5m, "KG", DateTimeOffset.UtcNow.AddDays(3)),
                }),
            "key-create-1");

        PurchaseRequisition? requisition = await db.PurchaseRequisitions
            .Include(r => r.Lines)
            .FirstAsync(r => r.Id == id);

        Assert.Equal(RequisitionStatus.Draft, requisition.Status);
        Assert.Null(requisition.RequisitionNumber);
        Assert.Equal(2, requisition.Lines.Count);
        Assert.Equal(resolver.BranchId, requisition.BranchId);
    }

    [Fact]
    public async Task PRC_001_CreateRequisition_RejectsEmptyProductId()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRequisitionAsync(
            new CreateRequisitionCommand(
                Guid.NewGuid(),
                "bad",
                new List<RequisitionLineInput> { new(Guid.Empty, 1m, "EA", null) }),
            "key-empty-product"));
    }

    [Fact]
    public async Task PRC_001_CreateRequisition_RejectsZeroQty()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRequisitionAsync(
            new CreateRequisitionCommand(
                Guid.NewGuid(),
                "bad",
                new List<RequisitionLineInput> { new(Guid.NewGuid(), 0m, "EA", null) }),
            "key-zero-qty"));
    }

    [Fact]
    public async Task PRC_001_CreateRequisition_RejectsNoLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRequisitionAsync(
            new CreateRequisitionCommand(Guid.NewGuid(), "empty", new List<RequisitionLineInput>()),
            "key-no-lines"));
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_DraftToSubmitted()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var idempotency = new FakeIdempotencyStore();
        var outbox = new FakeOutbox();
        var sequences = new FakeDocumentSequence();
        var service = BuildService(db, resolver, idempotency, outbox, sequences, new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await CreateDraft(service, resolver.BranchId, "submit-1");

        await service.SubmitRequisitionAsync(id, "submit-key-1");

        PurchaseRequisition? requisition = await db.PurchaseRequisitions.FindAsync(id);
        Assert.NotNull(requisition);
        Assert.Equal(RequisitionStatus.Submitted, requisition.Status);
        Assert.Equal("REQ000001", requisition.RequisitionNumber);
        Assert.Contains(outbox.Events, e => e.EventType == "RequisitionSubmitted");
        Assert.Contains(outbox.Events, e => e.EventType == "ApprovalRequested");
    }

    [Fact]
    public async Task PRC_002_SubmitRequisition_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await CreateDraft(service, resolver.BranchId, "submit-2");
        await service.SubmitRequisitionAsync(id, "submit-key-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SubmitRequisitionAsync(id, "submit-key-2b"));
    }

    [Fact]
    public async Task PRC_002_CancelRequisition_DraftToCancelled()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await CreateDraft(service, resolver.BranchId, "cancel-1");

        await service.CancelRequisitionAsync(id, "cancel-key-1");

        PurchaseRequisition? requisition = await db.PurchaseRequisitions.FindAsync(id);
        Assert.NotNull(requisition);
        Assert.Equal(RequisitionStatus.Cancelled, requisition.Status);
    }

    [Fact]
    public async Task PRC_002_CancelRequisition_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await CreateDraft(service, resolver.BranchId, "cancel-2");
        await service.CancelRequisitionAsync(id, "cancel-key-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CancelRequisitionAsync(id, "cancel-key-2b"));
    }

    [Fact]
    public async Task PRC_002_InvalidTransition_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory());

        Guid id = await CreateDraft(service, resolver.BranchId, "transition-1");
        await service.CancelRequisitionAsync(id, "cancel-key-t1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SubmitRequisitionAsync(id, "submit-key-t1"));
    }

    private static async Task<Guid> CreateDraft(
        RequisitionCommandService service, Guid? branchId, string key)
    {
        return await service.CreateRequisitionAsync(
            new CreateRequisitionCommand(
                Guid.NewGuid(),
                "draft",
                new List<RequisitionLineInput> { new(Guid.NewGuid(), 1m, "EA", null) }),
            key);
    }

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

    private sealed class FakePermissionResolver(bool grant) : IPermissionResolver
    {
        public bool Grant { get; } = grant;

        public Task<bool> HasPermissionAsync(Guid userId, string permissionCode, CancellationToken cancellationToken = default)
            => Task.FromResult(Grant);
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
}