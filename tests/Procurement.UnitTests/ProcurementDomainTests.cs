using System.Security.Cryptography;
using System.Text;
using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Contracts.Comparison;
using SupplyForge.Procurement.Infrastructure;
using SupplyForge.Procurement.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Procurement.UnitTests;

/// <summary>
/// Unit tests for the RFQ, Quote, Award and PO domain services (PRC-020–056).
/// Uses the EF InMemory provider plus lightweight fakes for the ports.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class ProcurementDomainTests
{
    private static ProcurementDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<ProcurementDbContext>()
            .UseInMemoryDatabase($"procurement-domain-{Guid.NewGuid():N}")
            .Options;
        return new ProcurementDbContext(options, SystemBranchScope.Create());
    }

    private static RfqService BuildRfqService(
        ProcurementDbContext db,
        FakeWarehouseBranchResolver resolver,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeDocumentSequence sequences,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard)
    {
        return new RfqService(
            db,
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

    private static QuoteService BuildQuoteService(
        ProcurementDbContext db,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard)
    {
        return new QuoteService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            audit,
            sessionFactory,
            branchGuard);
    }

    private static AwardService BuildAwardService(
        ProcurementDbContext db,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard)
    {
        return new AwardService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            audit,
            sessionFactory,
            branchGuard);
    }

    private static PurchaseOrderService BuildPoService(
        ProcurementDbContext db,
        FakeWarehouseBranchResolver resolver,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeDocumentSequence sequences,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard)
    {
        return new PurchaseOrderService(
            db,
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

    #region PRC-020 / PRC-021: RFQ

    [Fact]
    public async Task PRC_020_CreateRfq_DraftStatus_ValidLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await service.CreateRfqAsync(
            new CreateRfqCommand(
                Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(3), "need parts",
                new List<RfqLineInput>
                {
                    new(Guid.NewGuid(), 5m, "EA", null),
                    new(Guid.NewGuid(), 2.5m, "KG", DateTimeOffset.UtcNow.AddDays(5)),
                }),
            "key-rfq-create-1");

        Rfq? rfq = await db.Rfqs.Include(r => r.Lines).FirstAsync(r => r.Id == id);
        Assert.Equal(RfqStatus.Draft, rfq.Status);
        Assert.Null(rfq.RfqNumber);
        Assert.Equal(2, rfq.Lines.Count);
        Assert.Equal(resolver.BranchId, rfq.BranchId);
    }

    [Fact]
    public async Task PRC_020_CreateRfq_RejectsEmptyLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRfqAsync(
            new CreateRfqCommand(Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(3), "bad",
                new List<RfqLineInput>()),
            "key-rfq-empty-lines"));
    }

    [Fact]
    public async Task PRC_020_CreateRfq_RejectsZeroQty()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRfqAsync(
            new CreateRfqCommand(Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(3), "bad",
                new List<RfqLineInput> { new(Guid.NewGuid(), 0m, "EA", null) }),
            "key-rfq-zero-qty"));
    }

    [Fact]
    public async Task PRC_020_CreateRfq_RejectsEmptyProductId()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRfqAsync(
            new CreateRfqCommand(Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(3), "bad",
                new List<RfqLineInput> { new(Guid.Empty, 1m, "EA", null) }),
            "key-rfq-empty-product"));
    }

    [Fact]
    public async Task PRC_020_CreateRfq_RejectsPastDeadline()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateRfqAsync(
            new CreateRfqCommand(Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(-1), "past",
                new List<RfqLineInput> { new(Guid.NewGuid(), 1m, "EA", null) }),
            "key-rfq-past-deadline"));
    }

    [Fact]
    public async Task PRC_021_SendRfq_DraftToSent_AllocatesNumber()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftRfq(service, resolver.BranchId, "send-rfq-1");
        await service.SendRfqAsync(id, "key-send-rfq-1");

        Rfq? rfq = await db.Rfqs.FirstAsync(r => r.Id == id);
        Assert.Equal(RfqStatus.Sent, rfq.Status);
        Assert.NotNull(rfq.RfqNumber);
        Assert.Equal("RFQ000001", rfq.RfqNumber);
    }

    [Fact]
    public async Task PRC_021_SendRfq_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftRfq(service, resolver.BranchId, "send-rfq-2");
        await service.SendRfqAsync(id, "key-send-rfq-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SendRfqAsync(id, "key-send-rfq-2b"));
    }

    [Fact]
    public async Task PRC_021_CancelRfq_DraftToCancelled()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftRfq(service, resolver.BranchId, "cancel-rfq-1");
        await service.CancelRfqAsync(id, "key-cancel-rfq-1");

        Rfq? rfq = await db.Rfqs.FirstAsync(r => r.Id == id);
        Assert.Equal(RfqStatus.Cancelled, rfq.Status);
    }

    [Fact]
    public async Task PRC_021_CancelRfq_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftRfq(service, resolver.BranchId, "cancel-rfq-2");
        await service.SendRfqAsync(id, "key-send-rfq-2c");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CancelRfqAsync(id, "key-cancel-rfq-2b"));
    }

    #endregion

    #region PRC-022: Quote

    [Fact]
    public async Task PRC_022_EnterQuote_ReceivedStatus_AgainstSentRfq()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "enter-quote-rfq-1");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-enter-quote-1");

        Guid quoteId = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-1");

        Quote? quote = await db.Quotes.FirstAsync(q => q.Id == quoteId);
        Assert.Equal(QuoteStatus.Received, quote.Status);
        Assert.Equal(10m, quote.Price);
        Assert.Equal(5m, quote.Qty);
        Assert.Equal(3, quote.LeadTimeDays);

        Rfq? rfq = await db.Rfqs.FirstAsync(r => r.Id == rfqId);
        Assert.Equal(RfqStatus.ReceivingQuotes, rfq.Status);
    }

    [Fact]
    public async Task PRC_022_EnterQuote_RejectsNonSentRfq()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "enter-quote-rfq-2");

        await Assert.ThrowsAsync<InvalidOperationException>(() => quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-2"));
    }

    [Fact]
    public async Task PRC_022_EnterQuote_RejectsZeroPrice()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "enter-quote-rfq-3");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-enter-quote-3");

        await Assert.ThrowsAsync<ArgumentException>(() => quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 0m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-zero-price"));
    }

    [Fact]
    public async Task PRC_022_AcceptQuote_ReceivedToAccepted()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "accept-quote-rfq-1");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-accept-quote-1");
        Guid quoteId = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-accept-1");

        await quoteService.AcceptQuoteAsync(quoteId, "key-accept-quote-1");

        Quote? quote = await db.Quotes.FirstAsync(q => q.Id == quoteId);
        Assert.Equal(QuoteStatus.Accepted, quote.Status);
        Assert.NotNull(quote.AcceptedAt);
    }

    [Fact]
    public async Task PRC_022_RejectQuote_ReceivedToRejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "reject-quote-rfq-1");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-reject-quote-1");
        Guid quoteId = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-reject-1");

        await quoteService.RejectQuoteAsync(quoteId, "key-reject-quote-1");

        Quote? quote = await db.Quotes.FirstAsync(q => q.Id == quoteId);
        Assert.Equal(QuoteStatus.Rejected, quote.Status);
    }

    [Fact]
    public async Task PRC_022_AcceptQuote_RejectsNonReceived()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "accept-quote-rfq-2");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-accept-quote-2");
        Guid quoteId = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(
                rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "terms",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }),
            "key-enter-quote-accept-2");
        await quoteService.AcceptQuoteAsync(quoteId, "key-accept-quote-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            quoteService.AcceptQuoteAsync(quoteId, "key-accept-quote-2b"));
    }

    #endregion

    #region PRC-032: Award

    [Fact]
    public async Task PRC_032_AwardQuotes_ClosesRfq_RejectsNonAwarded()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var awardService = BuildAwardService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "award-rfq-1");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-award-1");
        Guid q1 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-enter-q1");
        Guid q2 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 12m, 5m, 5, DateTimeOffset.UtcNow.AddDays(10), "t2",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-enter-q2");
        await quoteService.AcceptQuoteAsync(q1, "key-accept-q1");
        await quoteService.AcceptQuoteAsync(q2, "key-accept-q2");

        IReadOnlyList<Guid> awarded = await awardService.AwardQuotesAsync(
            new AwardQuotesCommand(rfqId, new List<Guid> { q1 }, true, null),
            "key-award-1");

        Assert.Equal(new List<Guid> { q1 }, awarded.ToList());
        Rfq? rfq = await db.Rfqs.FirstAsync(r => r.Id == rfqId);
        Assert.Equal(RfqStatus.Closed, rfq.Status);
        Quote? q2Rejected = await db.Quotes.FirstAsync(q => q.Id == q2);
        Assert.Equal(QuoteStatus.Rejected, q2Rejected.Status);
    }

    [Fact]
    public async Task PRC_032_AwardQuotes_RejectsNonBestWithoutJustification()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var awardService = BuildAwardService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "award-rfq-2");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-award-2");
        Guid q1 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-enter-q-nonbest");
        await quoteService.AcceptQuoteAsync(q1, "key-accept-q-nonbest");

        await Assert.ThrowsAsync<InvalidOperationException>(() => awardService.AwardQuotesAsync(
            new AwardQuotesCommand(rfqId, new List<Guid> { q1 }, false, null),
            "key-award-nonbest-just"));
    }

    [Fact]
    public async Task PRC_032_AwardQuotes_RejectsNonAcceptedQuote()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var awardService = BuildAwardService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "award-rfq-3");
        await rfqService.SendRfqAsync(rfqId, "key-send-rfq-award-3");
        Guid q1 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-enter-q-notaccepted");

        await Assert.ThrowsAsync<InvalidOperationException>(() => awardService.AwardQuotesAsync(
            new AwardQuotesCommand(rfqId, new List<Guid> { q1 }, true, null),
            "key-award-notaccepted"));
    }

    #endregion

    #region PRC-050 / PRC-052 / PRC-054 / PRC-055: Purchase Order

    [Fact]
    public async Task PRC_050_CreatePurchaseOrder_DraftStatus_ValidLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "need stock",
                new List<PurchaseOrderLineInput>
                {
                    new(Guid.NewGuid(), 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                    new(Guid.NewGuid(), 5m, "KG", 50m, 5m, DateTimeOffset.UtcNow.AddDays(8)),
                }),
            "key-po-create-1");

        PurchaseOrder? po = await db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Draft, po.Status);
        Assert.Null(po.PoNumber);
        Assert.Equal(2, po.Lines.Count);
        Assert.Equal(resolver.BranchId, po.BranchId);
    }

    [Fact]
    public async Task PRC_050_CreatePurchaseOrder_RejectsEmptyLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "bad", new List<PurchaseOrderLineInput>()),
            "key-po-empty-lines"));
    }

    [Fact]
    public async Task PRC_050_CreatePurchaseOrder_RejectsPastExpectedDate()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(-1), "past",
                new List<PurchaseOrderLineInput> { new(Guid.NewGuid(), 1m, "EA", 10m, 0m, DateTimeOffset.UtcNow.AddDays(1)) }),
            "key-po-past-date"));
    }

    [Fact]
    public async Task PRC_052_SendPurchaseOrder_DraftToSent_AllocatesNumber()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "send-po-1", Guid.NewGuid());
        await service.SendPurchaseOrderAsync(id, "key-send-po-1");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Sent, po.Status);
        Assert.NotNull(po.PoNumber);
        Assert.Equal("PO000001", po.PoNumber);
        Assert.NotNull(po.SentAt);
    }

    [Fact]
    public async Task PRC_052_SendPurchaseOrder_RejectsSent()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "send-po-2", Guid.NewGuid());
        await service.SendPurchaseOrderAsync(id, "key-send-po-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.SendPurchaseOrderAsync(id, "key-send-po-2b"));
    }

    [Fact]
    public async Task PRC_054_CancelPurchaseOrder_DraftToCancelled_NoReceipt()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "cancel-po-1", Guid.NewGuid());
        await service.CancelPurchaseOrderAsync(id, "key-cancel-po-1");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Cancelled, po.Status);
    }

    [Fact]
    public async Task PRC_054_CancelPurchaseOrder_RejectsReceived()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid product = Guid.NewGuid();
        Guid id = await CreateDraftPo(service, resolver.BranchId, "cancel-po-2", product);
        await ReceivePo(service, id, product, 5m, "key-receive-cancel-po-2");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CancelPurchaseOrderAsync(id, "key-cancel-po-2b"));
    }

    [Fact]
    public async Task PRC_055_ReceivePurchaseOrder_PartiallyReceived()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid product = Guid.NewGuid();
        Guid id = await CreateDraftPo(service, resolver.BranchId, "receive-po-1", product);
        await ReceivePo(service, id, product, 5m, "key-receive-po-1");

        PurchaseOrder? po = await db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.PartiallyReceived, po.Status);
        Assert.Equal(5m, po.Lines.First().ReceivedQty);
    }

    [Fact]
    public async Task PRC_055_ReceivePurchaseOrder_Received_AllLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid product = Guid.NewGuid();
        Guid id = await CreateDraftPo(service, resolver.BranchId, "receive-po-2", product);
        await ReceivePo(service, id, product, 10m, "key-receive-po-2");

        PurchaseOrder? po = await db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Received, po.Status);
        Assert.Equal(10m, po.Lines.First().ReceivedQty);
    }

    [Fact]
    public async Task PRC_056_ReceivePurchaseOrder_RejectsOverReceiptWithoutOverride()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid product = Guid.NewGuid();
        Guid id = await CreateDraftPo(service, resolver.BranchId, "receive-po-3", product);
        await ReceivePo(service, id, product, 10m, "key-receive-po-3a");

        await Assert.ThrowsAsync<InvalidOperationException>(() => ReceivePo(service, id, product, 1m, "key-receive-po-3b"));
    }

    [Fact]
    public async Task PRC_056_ReceivePurchaseOrder_AllowsOverReceiptWithOverride()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid product = Guid.NewGuid();
        Guid id = await CreateDraftPo(service, resolver.BranchId, "receive-po-4", product);
        await ReceivePo(service, id, product, 10m, "key-receive-po-4a"); // fully received
        await ReceivePo(service, id, product, 5m, "key-receive-po-4b", 50m, true); // over-receipt with override

        PurchaseOrder? po = await db.PurchaseOrders.Include(p => p.Lines).FirstAsync(p => p.Id == id);
        Assert.Equal(15m, po.Lines.First().ReceivedQty);
    }

    #endregion

    #region Helpers

    private static async Task<Guid> CreateDraftRfq(RfqService service, Guid? branchId, string key)
    {
        return await service.CreateRfqAsync(
            new CreateRfqCommand(
                Guid.NewGuid(), null, DateTimeOffset.UtcNow.AddDays(3), "draft",
                new List<RfqLineInput> { new(Guid.NewGuid(), 1m, "EA", null) }),
            key);
    }

    private static async Task<Guid> CreateDraftPo(PurchaseOrderService service, Guid? branchId, string key, Guid productId)
    {
        return await service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "draft",
                new List<PurchaseOrderLineInput>
                {
                    new(productId, 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            key);
    }

    private static async Task ReceivePo(
        PurchaseOrderService service, Guid poId, Guid productId, decimal qty, string key,
        decimal tolerance = 0m, bool overrideFlag = false)
    {
        await service.ReceivePurchaseOrderAsync(
            new ReceivePurchaseOrderCommand(
                poId,
                new List<ReceiveLineInput> { new(productId, qty, null) },
                tolerance,
                overrideFlag),
            key);
    }

    #endregion

    #region PRC-057: Revise Expected Date

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_SentToNewDate_RecordsHistory_IncrementsRevision()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-1", Guid.NewGuid());
        DateTimeOffset originalDate = DateTimeOffset.UtcNow.AddDays(7);
        await service.SendPurchaseOrderAsync(id, "key-send-po-revise-1");

        var newDate = originalDate.AddDays(3);
        await service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, newDate, "Supplier delay"),
            "key-revise-expected-date-1");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(newDate.Date, po.ExpectedDate.Date);
        Assert.Equal(1, po.RevisionNumber);

        var history = await db.PurchaseOrderExpectedDateHistories.FirstAsync(h => h.PurchaseOrderId == id);
        Assert.Equal(originalDate.Date, history.OldExpectedDate!.Value.Date);
        Assert.Equal(newDate.Date, history.NewExpectedDate.Date);
        Assert.Equal("Supplier delay", history.Reason);
        Assert.NotNull(history.ChangedByUserId);
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_DraftToNewDate_NoRevisionIncrement()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-2", Guid.NewGuid());

        var newDate = DateTimeOffset.UtcNow.AddDays(10);
        await service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, newDate, "Supplier delay"),
            "key-revise-expected-date-2");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(0, po.RevisionNumber);

        var history = await db.PurchaseOrderExpectedDateHistories.FirstAsync(h => h.PurchaseOrderId == id);
        Assert.NotNull(history.OldExpectedDate);
        Assert.Equal(newDate.Date, history.NewExpectedDate.Date);
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_RejectsCancelled()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-3", Guid.NewGuid());
        await service.CancelPurchaseOrderAsync(id, "key-cancel-po-revise-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, DateTimeOffset.UtcNow.AddDays(10), "Supplier delay"),
            "key-revise-expected-date-3"));
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_RejectsClosed()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-4", Guid.NewGuid());
        await service.SendPurchaseOrderAsync(id, "key-send-po-revise-2");

        // Closed is set by some other process. Set it directly.
        var po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        po.Status = PurchaseOrderStatus.Closed;
        po.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, DateTimeOffset.UtcNow.AddDays(10), "Supplier delay"),
            "key-revise-expected-date-4"));
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_RejectsRejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-5", Guid.NewGuid());
        var po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        po.Status = PurchaseOrderStatus.Rejected;
        po.UpdatedAt = DateTimeOffset.UtcNow;
        await db.SaveChangesAsync();

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, DateTimeOffset.UtcNow.AddDays(10), "Supplier delay"),
            "key-revise-expected-date-5"));
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_RejectsPastDate()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-6", Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() => service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, DateTimeOffset.UtcNow.AddDays(-1), "Supplier delay"),
            "key-revise-expected-date-6"));
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_RejectsEmptyReason()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-7", Guid.NewGuid());

        await Assert.ThrowsAsync<ArgumentException>(() => service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, DateTimeOffset.UtcNow.AddDays(10), ""),
            "key-revise-expected-date-7"));
    }

    [Fact]
    public async Task PRC_057_ReviseExpectedDate_NoChange_IsIdempotentNoOp()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        Guid id = await CreateDraftPo(service, resolver.BranchId, "key-revise-expected-date-8", Guid.NewGuid());
        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        DateTimeOffset currentDate = po.ExpectedDate;

        await service.ReviseExpectedDateAsync(
            new ReviseExpectedDateCommand(id, currentDate, "Same date"),
            "key-revise-expected-date-8");

        var historyCount = await db.PurchaseOrderExpectedDateHistories.CountAsync(h => h.PurchaseOrderId == id);
        Assert.Equal(0, historyCount);
    }

    [Fact]
    public void PRC_057_IsLate_PastExpectedDate_NotReceived_ReturnsTrue()
    {
        var po = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            Status = PurchaseOrderStatus.Sent,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
        };
        Assert.True(po.IsLate);
    }

    [Fact]
    public void PRC_057_IsLate_FutureExpectedDate_ReturnsFalse()
    {
        var po = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            Status = PurchaseOrderStatus.Sent,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(7),
        };
        Assert.False(po.IsLate);
    }

    [Fact]
    public void PRC_057_IsLate_ReceivedPo_ReturnsFalse()
    {
        var po = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            Status = PurchaseOrderStatus.Received,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
        };
        Assert.False(po.IsLate);
    }

    [Fact]
    public void PRC_057_IsLate_CancelledPo_ReturnsFalse()
    {
        var po = new PurchaseOrder
        {
            Id = Guid.NewGuid(),
            Status = PurchaseOrderStatus.Cancelled,
            ExpectedDate = DateTimeOffset.UtcNow.AddDays(-1),
        };
        Assert.False(po.IsLate);
    }

    #endregion

    #region PRC-030: Side-by-side quote comparison

    private sealed class RestrictiveBranchGuard : IBranchGuard
    {
        private readonly Guid _allowedBranchId;

        public RestrictiveBranchGuard(Guid allowedBranchId)
        {
            _allowedBranchId = allowedBranchId;
        }

        public void RequireAccess(Guid branchId)
        {
            if (branchId != _allowedBranchId)
            {
                throw new InvalidOperationException("Branch access denied (BRN-010).");
            }
        }

        public bool TryRequireAccess(Guid branchId) => branchId == _allowedBranchId;

        public bool CanAccessAllBranches => false;
    }

    private static QuoteComparisonService BuildQuoteComparisonService(
        ProcurementDbContext db,
        IBranchGuard branchGuard)
    {
        return new QuoteComparisonService(db, branchGuard);
    }

    [Fact]
    public async Task PRC_030_CompareQuotes_ReturnsAllQuotes_SideBySide()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var comparisonService = BuildQuoteComparisonService(db, new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "key-compare-rfq-1");
        await rfqService.SendRfqAsync(rfqId, "key-compare-send-1");

        Guid q1 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-compare-q1");
        Guid q2 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 8m, 5m, 5, DateTimeOffset.UtcNow.AddDays(10), "t2",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-compare-q2");

        IReadOnlyList<QuoteComparisonDto> result = await comparisonService.CompareQuotesAsync(rfqId);

        Assert.Equal(2, result.Count);
        // Ordered by price ascending: q2 (8m) first, q1 (10m) second
        Assert.Equal(8m, result[0].Price);
        Assert.Equal(10m, result[1].Price);
        Assert.Equal(q2, result[0].QuoteId);
        Assert.Equal(q1, result[1].QuoteId);
        Assert.False(result[0].IsAccepted);
        Assert.False(result[1].IsAccepted);
    }

    [Fact]
    public async Task PRC_030_CompareQuotes_RejectsUnknownRfq()
    {
        await using var db = NewContext();
        var comparisonService = BuildQuoteComparisonService(db, new FakeBranchGuard());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            comparisonService.CompareQuotesAsync(Guid.NewGuid()));
    }

    [Fact]
    public async Task PRC_030_CompareQuotes_BranchIsolation()
    {
        await using var db = NewContext();
        var allowedBranchId = Guid.NewGuid();
        var deniedBranchId = Guid.NewGuid();
        var resolver = new FakeWarehouseBranchResolver(allowedBranchId);
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var comparisonService = BuildQuoteComparisonService(db, new RestrictiveBranchGuard(deniedBranchId));

        Guid rfqId = await CreateDraftRfq(rfqService, allowedBranchId, "key-compare-iso-1");
        await rfqService.SendRfqAsync(rfqId, "key-compare-iso-send-1");
        await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-compare-iso-q1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            comparisonService.CompareQuotesAsync(rfqId));
    }

    [Fact]
    public async Task PRC_030_CompareQuotes_AcceptedQuote_MarksIsAcceptedTrue()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var rfqService = BuildRfqService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var quoteService = BuildQuoteService(db, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());
        var comparisonService = BuildQuoteComparisonService(db, new FakeBranchGuard());

        Guid rfqId = await CreateDraftRfq(rfqService, resolver.BranchId, "key-compare-accepted-1");
        await rfqService.SendRfqAsync(rfqId, "key-compare-accepted-send-1");
        Guid q1 = await quoteService.EnterQuoteAsync(
            new EnterQuoteCommand(rfqId, Guid.NewGuid(), 10m, 5m, 3, DateTimeOffset.UtcNow.AddDays(10), "t1",
                new List<QuoteLineInput> { new(Guid.NewGuid(), 5m, "EA") }), "key-compare-accepted-q1");
        await quoteService.AcceptQuoteAsync(q1, "key-compare-accepted-accept-1");

        IReadOnlyList<QuoteComparisonDto> result = await comparisonService.CompareQuotesAsync(rfqId);

        Assert.Single(result);
        Assert.True(result[0].IsAccepted);
    }

    #endregion

    #region PRC-023: Skip RFQ below amount / direct PO

    [Fact]
    public async Task PRC_023_CreateDirectPo_BelowThreshold_Allowed()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        // 10 qty × 100 price + 0 tax = 1000 < 5000 threshold
        Guid id = await service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "direct po below threshold",
                new List<PurchaseOrderLineInput>
                {
                    new(Guid.NewGuid(), 10m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-direct-po-below-1");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Draft, po.Status);
        Assert.Equal("direct", po.Source);
    }

    [Fact]
    public async Task PRC_023_CreateDirectPo_AboveThreshold_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        // 60 qty × 100 price + 0 tax = 6000 > 5000 threshold
        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "direct po above threshold",
                new List<PurchaseOrderLineInput>
                {
                    new(Guid.NewGuid(), 60m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-direct-po-above-1"));
    }

    [Fact]
    public async Task PRC_023_CreateDirectPo_AtThreshold_Allowed()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildPoService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard());

        // 50 qty × 100 price + 0 tax = 5000 == threshold (boundary, allowed)
        Guid id = await service.CreatePurchaseOrderAsync(
            new CreatePurchaseOrderCommand(
                Guid.NewGuid(), "direct", null, Guid.NewGuid(),
                DateTimeOffset.UtcNow.AddDays(7), "direct po at threshold",
                new List<PurchaseOrderLineInput>
                {
                    new(Guid.NewGuid(), 50m, "EA", 100m, 0m, DateTimeOffset.UtcNow.AddDays(7)),
                }),
            "key-direct-po-at-1");

        PurchaseOrder? po = await db.PurchaseOrders.FirstAsync(p => p.Id == id);
        Assert.Equal(PurchaseOrderStatus.Draft, po.Status);
        Assert.Equal("direct", po.Source);
    }

    #endregion
}
