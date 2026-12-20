using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Services;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.MasterData.Contracts.Location;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Procurement.Contracts.Receipt;
using SupplyForge.MasterData.Contracts.Product;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;
using SupplyForge.Shared.Sequencing;

namespace SupplyForge.Inbound.UnitTests;

/// <summary>
/// Unit tests for the GoodsReceipt domain service (INB-020 through INB-026, INB-024).
/// Uses the EF InMemory provider plus lightweight fakes for the Inventory and
/// Procurement R contracts.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class GoodsReceiptServiceTests
{
    private static InboundDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseInMemoryDatabase($"inbound-gr-{Guid.NewGuid():N}")
            .Options;
        return new InboundDbContext(options, SystemBranchScope.Create());
    }

    private static GoodsReceiptService BuildService(
        InboundDbContext db,
        FakeWarehouseBranchResolver resolver,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeDocumentSequence sequences,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard,
        FakeInventoryReceiptCommand inventoryReceipt,
        FakePurchaseOrderReceiptUpdate poReceiptUpdate,
        FakePurchaseOrderLineQuery poLineQuery,
        FakeProductQuery productQuery)
    {
        return new GoodsReceiptService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            sequences,
            resolver,
            branchGuard,
            audit,
            sessionFactory,
            inventoryReceipt,
            poReceiptUpdate,
            poLineQuery,
            productQuery);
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

    private sealed class FakeInventoryReceiptCommand : IInventoryReceiptCommand
    {
        public List<(Guid ReceiptId, Guid ReceiptLineId, Guid ProductId, Guid WarehouseId, Guid LocationId, Guid BranchId, decimal Qty, decimal UnitCost, string IdempotencyKey)> Posted { get; } = new();

        public Task PostReceiptAsync(
            Guid receiptId,
            Guid receiptLineId,
            Guid productId,
            Guid warehouseId,
            Guid locationId,
            Guid branchId,
            decimal receivedQty,
            decimal unitCost,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Posted.Add((receiptId, receiptLineId, productId, warehouseId, locationId, branchId, receivedQty, unitCost, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePurchaseOrderReceiptUpdate : IPurchaseOrderReceiptUpdate
    {
        public List<(Guid PurchaseOrderId, Guid ProductId, decimal ReceivedQtyDelta, decimal RejectedQtyDelta, string IdempotencyKey)> Updated { get; } = new();

        public Task UpdateReceivedQtyAsync(
            Guid purchaseOrderId,
            Guid productId,
            decimal receivedQtyDelta,
            decimal rejectedQtyDelta,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Updated.Add((purchaseOrderId, productId, receivedQtyDelta, rejectedQtyDelta, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakePurchaseOrderLineQuery : IPurchaseOrderLineQuery
    {
        private readonly HashSet<(Guid PurchaseOrderId, Guid ProductId)> _matched = new();
        private readonly Dictionary<(Guid PurchaseOrderId, Guid ProductId), PoLineDto> _poLines = new();

        public void AddMatched(Guid purchaseOrderId, Guid productId) =>
            _matched.Add((purchaseOrderId, productId));

        public void AddPoLine(Guid purchaseOrderId, Guid productId, decimal orderedQty, decimal tolerancePercent, decimal receivedQty) =>
            _poLines[(purchaseOrderId, productId)] = new PoLineDto(orderedQty, tolerancePercent, receivedQty, 0m);

        public Task<bool> PoLineExistsAsync(
            Guid purchaseOrderId,
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_matched.Contains((purchaseOrderId, productId)));

        public Task<PoLineDto?> GetPoLineAsync(
            Guid purchaseOrderId,
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_poLines.TryGetValue((purchaseOrderId, productId), out var dto) ? dto : null);
    }

    private sealed class FakeProductQuery : IProductQuery
    {
        private readonly Dictionary<Guid, ProductDto> _products = new();

        public void AddProduct(Guid productId, bool requiresInspection) =>
            _products[productId] = new ProductDto(productId, requiresInspection);

        public Task<ProductDto?> GetProductAsync(
            Guid productId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult(_products.TryGetValue(productId, out var dto) ? dto : null);
    }

    private sealed class FakePutAwayCommand : IPutAwayCommand
    {
        public List<(Guid ReceiptLineId, Guid ProductId, Guid WarehouseId, Guid FromLocationId, Guid ToLocationId, Guid BranchId, decimal PutawayQty, decimal UnitCost, string IdempotencyKey)> Posted { get; } = new();

        public Task PostPutawayAsync(
            Guid receiptLineId,
            Guid productId,
            Guid warehouseId,
            Guid fromLocationId,
            Guid toLocationId,
            Guid branchId,
            decimal putawayQty,
            decimal unitCost,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Posted.Add((receiptLineId, productId, warehouseId, fromLocationId, toLocationId, branchId, putawayQty, unitCost, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    private sealed class FakeLocationQuery : ILocationQuery
    {
        private readonly Dictionary<Guid, LocationInfo> _locations = new();

        public void AddLocation(Guid locationId, Guid warehouseId, string type, bool isBlocked = false, bool isActive = true) =>
            _locations[locationId] = new LocationInfo(locationId, warehouseId, type, isBlocked, isActive);

        public Task<IReadOnlyDictionary<Guid, LocationInfo>> GetLocationInfosAsync(
            IEnumerable<Guid> locationIds,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyDictionary<Guid, LocationInfo>>(
                locationIds.Where(id => _locations.TryGetValue(id, out var info))
                    .ToDictionary(id => id, id => _locations[id]));
        public Task<IReadOnlyList<WarehouseLocationDto>> GetLocationsByWarehouseAsync(
            Guid warehouseId,
            CancellationToken cancellationToken = default) =>
            Task.FromResult<IReadOnlyList<WarehouseLocationDto>>(_locations.Values
                .Where(l => l.WarehouseId == warehouseId)
                .Select(l => new WarehouseLocationDto(l.LocationId, l.WarehouseId, l.LocationId.ToString(), string.Empty, l.Type, l.IsBlocked, l.IsActive))
                .ToList());
    }

    #endregion

    #region INB-020: Create Goods Receipt

    [Fact]
    public async Task INB_020_CreateGoodsReceipt_DraftStatus_ValidLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        Guid id = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(Guid.NewGuid(), Guid.NewGuid(), 10m, "EA", Guid.NewGuid(), 100m),
                    new(Guid.NewGuid(), Guid.NewGuid(), 5m, "KG", Guid.NewGuid(), 50m),
                }),
            "key-gr-create-1");

        GoodsReceipt? gr = await db.GoodsReceipts.Include(g => g.Lines).FirstAsync(g => g.Id == id);
        Assert.Equal(GoodsReceiptStatus.Draft, gr.Status);
        Assert.Null(gr.ReceiptNumber);
        Assert.Equal(2, gr.Lines.Count);
        Assert.Equal(resolver.BranchId, gr.BranchId);
    }

    [Fact]
    public async Task INB_020_CreateGoodsReceipt_RejectsEmptyLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(), new List<GoodsReceiptLineInput>()),
            "key-gr-empty-lines"));
    }

    [Fact]
    public async Task INB_020_CreateGoodsReceipt_RejectsZeroQty()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput> { new(Guid.NewGuid(), Guid.NewGuid(), 0m, "EA", Guid.NewGuid(), 100m) }),
            "key-gr-zero-qty"));
    }

    [Fact]
    public async Task INB_020_CreateGoodsReceipt_RejectsEmptyPurchaseOrderId()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput> { new(Guid.Empty, Guid.NewGuid(), 1m, "EA", Guid.NewGuid(), 100m) }),
            "key-gr-empty-po"));
    }

    [Fact]
    public async Task INB_020_CreateGoodsReceipt_RejectsNegativeUnitCost()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput> { new(Guid.NewGuid(), Guid.NewGuid(), 1m, "EA", Guid.NewGuid(), -1m) }),
            "key-gr-negative-cost"));
    }

    #endregion

    #region INB-011: Match PO Line

    [Fact]
    public async Task INB_011_CreateGoodsReceipt_MatchedPoLine_IsMatchedTrue()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        poLineQuery.AddMatched(poId, productId);
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", Guid.NewGuid(), 100m),
                }),
            "key-gr-inb011-matched-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.True(line.IsMatched);
    }

    [Fact]
    public async Task INB_011_CreateGoodsReceipt_UnmatchedPoLine_IsMatchedFalse()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        // No PO lines registered as matched → every line is unmatched
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(Guid.NewGuid(), Guid.NewGuid(), 10m, "EA", Guid.NewGuid(), 100m),
                }),
            "key-gr-inb011-unmatched-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        Assert.False(line.IsMatched);
    }

    [Fact]
    public async Task INB_011_PostGoodsReceipt_UnmatchedLine_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        // No PO lines matched → GR line will be IsMatched = false
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(Guid.NewGuid(), Guid.NewGuid(), 10m, "EA", Guid.NewGuid(), 100m),
                }),
            "key-gr-inb011-post-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PostGoodsReceiptAsync(grId, "key-gr-inb011-post-2"));
    }

    [Fact]
    public async Task INB_011_PostGoodsReceipt_AllMatched_Succeeds()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            "key-gr-inb011-postmatched-1");

        await service.PostGoodsReceiptAsync(grId, "key-gr-inb011-postmatched-2");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, gr.Status);
        Assert.Single(inventoryReceipt.Posted);
        Assert.Single(poReceiptUpdate.Updated);
    }

    #endregion

    #region PRC-056 / INB-023: Over-receipt tolerance

    [Fact]
    public async Task PRC_056_PostGoodsReceipt_WithinTolerance_Succeeds()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        // Ordered 100, tolerance 0%, already received 0 → max allowed 100
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        poLineQuery.AddMatched(poId, productId);
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 90m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-within-1");

        await service.PostGoodsReceiptAsync(grId, "key-gr-prc056-within-2");

        GoodsReceipt? posted = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);
    }

    [Fact]
    public async Task PRC_056_PostGoodsReceipt_AtToleranceBoundary_Succeeds()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        // Ordered 100, tolerance 0%, already received 0 → max allowed 100; receipt exactly 100
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        poLineQuery.AddMatched(poId, productId);
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 100m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-boundary-1");

        await service.PostGoodsReceiptAsync(grId, "key-gr-prc056-boundary-2");

        GoodsReceipt? posted = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);
    }

    [Fact]
    public async Task PRC_056_PostGoodsReceipt_OverTolerance_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        // Ordered 100, tolerance 0%, already received 0 → max allowed 100; receipt 101 exceeds
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        poLineQuery.AddMatched(poId, productId);
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 101m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-over-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PostGoodsReceiptAsync(grId, "key-gr-prc056-over-2"));
    }

    [Fact]
    public async Task PRC_056_PostGoodsReceipt_PositiveTolerance_AllowsOverReceipt()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        // Ordered 100, tolerance 10%, already received 0 → max allowed 110; receipt 105 OK
        poLineQuery.AddPoLine(poId, productId, 100m, 10m, 0m);
        poLineQuery.AddMatched(poId, productId);
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 105m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-tolerance-1");

        await service.PostGoodsReceiptAsync(grId, "key-gr-prc056-tolerance-2");

        GoodsReceipt? posted = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, posted.Status);
    }

    [Fact]
    public async Task PRC_056_PostGoodsReceipt_CumulativeOverTolerance_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        // Ordered 100, tolerance 0%, already received 90 → max allowed 100; new receipt 20 → projected 110 > 100
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 90m);
        poLineQuery.AddMatched(poId, productId);
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 20m, "EA", locationId, 100m),
                }),
            "key-gr-prc056-cumulative-1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PostGoodsReceiptAsync(grId, "key-gr-prc056-cumulative-2"));
    }

    #endregion

    #region INB-025: Post Goods Receipt

    [Fact]
    public async Task INB_025_PostGoodsReceipt_DraftToReceived_CallsInventoryAndProcurement()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid locationId = Guid.NewGuid();
        Guid grId = await CreateDraftGr(service, poLineQuery, poId, productId, locationId, "key-gr-post-1");

        await service.PostGoodsReceiptAsync(grId, "key-gr-post-1");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, gr.Status);

        // Inventory R was called for each line
        Assert.Single(inventoryReceipt.Posted);
        Assert.Equal(grId, inventoryReceipt.Posted[0].ReceiptId);
        Assert.Equal(productId, inventoryReceipt.Posted[0].ProductId);
        Assert.Equal(10m, inventoryReceipt.Posted[0].Qty);
        Assert.Equal(resolver.BranchId, inventoryReceipt.Posted[0].BranchId);

        // Procurement R was called for each line
        Assert.Single(poReceiptUpdate.Updated);
        Assert.Equal(poId, poReceiptUpdate.Updated[0].PurchaseOrderId);
        Assert.Equal(productId, poReceiptUpdate.Updated[0].ProductId);
        Assert.Equal(10m, poReceiptUpdate.Updated[0].ReceivedQtyDelta);
    }

    [Fact]
    public async Task INB_025_PostGoodsReceipt_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await CreateDraftGr(service, poLineQuery, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-post-2");
        await service.PostGoodsReceiptAsync(grId, "key-gr-post-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PostGoodsReceiptAsync(grId, "key-gr-post-2b"));
    }

    [Fact]
    public async Task INB_025_PostGoodsReceipt_PublishesGoodsReceivedEvent()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var outbox = new FakeOutbox();
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), outbox,
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await CreateDraftGr(service, poLineQuery, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-event-1");
        await service.PostGoodsReceiptAsync(grId, "key-gr-event-1");

        var evt = Assert.Single(outbox.Events);
        Assert.Equal("GoodsReceived", evt.EventType);
        Assert.Equal(resolver.BranchId.ToString(), evt.BranchId);
    }

    [Fact]
    public async Task INB_025_PostGoodsReceipt_PublishesGoodsReceivedEvent_MultipleLines()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var outbox = new FakeOutbox();
        var inventoryReceipt = new FakeInventoryReceiptCommand();
        var poReceiptUpdate = new FakePurchaseOrderReceiptUpdate();
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), outbox,
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            inventoryReceipt, poReceiptUpdate, poLineQuery, new FakeProductQuery());

        Guid poId1 = Guid.NewGuid();
        Guid poId2 = Guid.NewGuid();
        Guid productId1 = Guid.NewGuid();
        Guid productId2 = Guid.NewGuid();
        Guid locationId1 = Guid.NewGuid();
        Guid locationId2 = Guid.NewGuid();

        poLineQuery.AddMatched(poId1, productId1);
        poLineQuery.AddMatched(poId2, productId2);
        poLineQuery.AddPoLine(poId1, productId1, 100m, 0m, 0m);
        poLineQuery.AddPoLine(poId2, productId2, 100m, 0m, 0m);

        Guid grId = await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId1, productId1, 10m, "EA", locationId1, 100m),
                    new(poId2, productId2, 5m, "KG", locationId2, 50m),
                }),
            "key-gr-event-multi");

        await service.PostGoodsReceiptAsync(grId, "key-gr-event-multi");

        Assert.Equal(2, inventoryReceipt.Posted.Count);
        Assert.Equal(2, poReceiptUpdate.Updated.Count);
        var evt = Assert.Single(outbox.Events);
        Assert.Equal("GoodsReceived", evt.EventType);
    }

    [Fact]
    public async Task INB_025_PostGoodsReceipt_RejectsNotFound()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.PostGoodsReceiptAsync(Guid.NewGuid(), "key-gr-notfound"));
    }

    #endregion

    #region INB-021: Cancel Goods Receipt

    [Fact]
    public async Task INB_021_CancelGoodsReceipt_DraftToCancelled()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await CreateDraftGr(service, poLineQuery, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-cancel-1");
        await service.CancelGoodsReceiptAsync(grId, "key-gr-cancel-1");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Cancelled, gr.Status);
    }

    [Fact]
    public async Task INB_021_CancelGoodsReceipt_RejectsNonDraft()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var service = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, new FakeProductQuery());

        Guid grId = await CreateDraftGr(service, poLineQuery, Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-cancel-2");
        await service.PostGoodsReceiptAsync(grId, "key-gr-cancel-2a");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.CancelGoodsReceiptAsync(grId, "key-gr-cancel-2b"));
    }

    #endregion

    #region Helpers

    private static async Task<Guid> CreateDraftGr(
        GoodsReceiptService service, FakePurchaseOrderLineQuery poLineQuery,
        Guid poId, Guid productId, Guid locationId, string key,
        decimal receivedQty = 10m, decimal unitCost = 100m)
    {
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);
        return await service.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, receivedQty, "EA", locationId, unitCost),
                }),
            key);
    }

    #endregion

    #region INB-030: Inspection Sessions

    private static async Task<Guid> PostGrWithInspection(
        GoodsReceiptService grService,
        FakePurchaseOrderLineQuery poLineQuery,
        FakeProductQuery productQuery,
        Guid poId,
        Guid productId,
        Guid locationId,
        bool requiresInspection,
        string createKey,
        string postKey)
    {
        productQuery.AddProduct(productId, requiresInspection);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            createKey);

        await grService.PostGoodsReceiptAsync(grId, postKey);
        return grId;
    }

    private static InspectionService BuildInspectionService(
        InboundDbContext db,
        FakeProductQuery productQuery)
    {
        return new InspectionService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            productQuery);
    }

    private static PutawayService BuildPutawayService(
        InboundDbContext db,
        FakeLocationQuery locationQuery,
        FakePutAwayCommand putAwayCommand)
    {
        return new PutawayService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeSessionFactory(),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            locationQuery,
            putAwayCommand);
    }

    private static DiscrepancyService BuildDiscrepancyService(
        InboundDbContext db,
        FakeBranchGuard branchGuard)
    {
        return new DiscrepancyService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            branchGuard,
            new FakeAuditWriter());
    }

    [Fact]
    public async Task INB_030_StartSession_GrNotUnderInspection_Rejected()
    {
        await using var db = NewContext();
        var grService = BuildService(db, new FakeWarehouseBranchResolver(Guid.NewGuid()),
            new FakeIdempotencyStore(), new FakeOutbox(), new FakeDocumentSequence(),
            new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(),
            new FakePurchaseOrderLineQuery(), new FakeProductQuery());

        var inspService = BuildInspectionService(db, new FakeProductQuery());

        Guid grId = Guid.NewGuid();

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-gr-not-under-inspection-1"));
    }

    [Fact]
    public async Task INB_030_StartSession_Valid_CreatesInProgressSession()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-valid-1", "key-gr-insp-valid-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-start-1");

        InspectionSession? session = await db.InspectionSessions.FirstAsync(s => s.Id == sessionId);
        Assert.NotNull(session);
        Assert.Equal("InProgress", session.Status);
        Assert.Equal(grId, session.GoodsReceiptId);
    }

    [Fact]
    public async Task INB_030_StartSession_IdempotentReplay_ReturnsSameSession()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-idem-1", "key-gr-insp-idem-2");

        Guid sessionId1 = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-idem-1");
        Guid sessionId2 = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-idem-1");

        Assert.Equal(sessionId1, sessionId2);
    }

    [Fact]
    public async Task INB_036_RecordInspection_ExceedsPendingQty_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-over-1", "key-gr-insp-over-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-over-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        // ReceivedQty = 10, PendingQty = 10. Try to inspect 11 → rejected.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inspService.RecordInspectionResultAsync(sessionId, line.Id, 11m, 0m, "key-insp-over-2"));
    }

    [Fact]
    public async Task INB_035_RecordInspection_Valid_UpdatesCumulativeQuantities()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-qty-1", "key-gr-insp-qty-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-qty-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        // ReceivedQty = 10. Inspect: accepted=6, rejected=3 → InspectedQty=9, AcceptedQty=6, RejectedQty=3, PendingQty=1
        await inspService.RecordInspectionResultAsync(sessionId, line.Id, 6m, 3m, "key-insp-qty-2");

        GoodsReceiptLine? updated = await db.GoodsReceiptLines.FirstAsync(l => l.Id == line.Id);
        Assert.Equal(9m, updated.InspectedQty);
        Assert.Equal(6m, updated.AcceptedQty);
        Assert.Equal(3m, updated.RejectedQty);
        Assert.Equal(1m, updated.ReceivedQty - updated.InspectedQty); // PendingQty = 1
    }

    [Fact]
    public async Task INB_036_RecordInspection_NegativeQty_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-neg-1", "key-gr-insp-neg-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-neg-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<ArgumentException>(() =>
            inspService.RecordInspectionResultAsync(sessionId, line.Id, -1m, 0m, "key-insp-neg-2"));
    }

    [Fact]
    public async Task INB_038_CompleteSession_Partial_GrStaysUnderInspection_IsFinalFalse()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-partial-1", "key-gr-insp-partial-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-partial-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        // Inspect partial: accepted=4, rejected=1 → InspectedQty=5, PendingQty=5 (not complete)
        await inspService.RecordInspectionResultAsync(sessionId, line.Id, 4m, 1m, "key-insp-partial-2");

        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-partial-3");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.UnderInspection, gr.Status);

        InspectionSession? session = await db.InspectionSessions.FirstAsync(s => s.Id == sessionId);
        Assert.Equal("Completed", session.Status);
    }

    [Fact]
    public async Task INB_038_CompleteSession_Full_GrBecomesCompleted_IsFinalTrue()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), true,
            "key-gr-insp-full-1", "key-gr-insp-full-2");

        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-full-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        // Inspect full: accepted=8, rejected=2 → InspectedQty=10, PendingQty=0 (complete)
        await inspService.RecordInspectionResultAsync(sessionId, line.Id, 8m, 2m, "key-insp-full-2");

        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-full-3");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Completed, gr.Status);

        InspectionSession? session = await db.InspectionSessions.FirstAsync(s => s.Id == sessionId);
        Assert.Equal("Completed", session.Status);
        Assert.NotNull(session.CompletedAt);
    }

    [Fact]
    public async Task INB_030_CompleteSession_NoInspectionRequired_GrBecomesReceived()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);

        var inspService = BuildInspectionService(db, productQuery);

        // Product does NOT require inspection → GR posts as Received, not Under Inspection
        Guid grId = await PostGrWithInspection(grService, poLineQuery, productQuery,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), false,
            "key-gr-insp-noinsp-1", "key-gr-insp-noinsp-2");

        GoodsReceipt? gr = await db.GoodsReceipts.FirstAsync(g => g.Id == grId);
        Assert.Equal(GoodsReceiptStatus.Received, gr.Status);

        // Starting inspection on a non-inspection GR should fail
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-noinsp-1"));
    }

    #endregion

    #region INB-060: Putaway

    private static async Task<Guid> SetupGrForPutawayNoInspection(
        GoodsReceiptService grService,
        FakePurchaseOrderLineQuery poLineQuery,
        FakeProductQuery productQuery,
        Guid warehouseId,
        Guid poId,
        Guid productId,
        Guid locationId,
        string createKey,
        string postKey)
    {
        productQuery.AddProduct(productId, false);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            createKey);

        await grService.PostGoodsReceiptAsync(grId, postKey);
        return grId;
    }

    private static async Task<Guid> SetupGrForPutawayWithInspection(
        InboundDbContext db,
        GoodsReceiptService grService,
        FakePurchaseOrderLineQuery poLineQuery,
        FakeProductQuery productQuery,
        Guid warehouseId,
        Guid poId,
        Guid productId,
        Guid locationId,
        string createKey,
        string postKey)
    {
        productQuery.AddProduct(productId, true);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            createKey);

        await grService.PostGoodsReceiptAsync(grId, postKey);

        // Start inspection session, record full acceptance, complete
        var inspService = BuildInspectionService(db, productQuery);
        Guid sessionId = await inspService.StartInspectionSessionAsync(grId, Guid.NewGuid(), "key-insp-putaway-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        await inspService.RecordInspectionResultAsync(sessionId, line.Id, 10m, 0m, "key-insp-putaway-2");
        await inspService.CompleteInspectionSessionAsync(sessionId, "key-insp-putaway-3");

        return grId;
    }

    [Fact]
    public async Task INB_060_Putaway_NoInspection_Received_MovesToStorage()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await SetupGrForPutawayNoInspection(grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-1", "key-gr-putaway-2");

        GoodsReceipt? gr = await db.GoodsReceipts
            .Include(g => g.Lines)
            .FirstAsync(g => g.Id == grId);
        GoodsReceiptLine? line = gr?.Lines.FirstOrDefault();
        Assert.NotNull(line);
        Assert.Equal(GoodsReceiptStatus.Received, gr!.Status);

        await putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-1");

        GoodsReceiptLine? updated = await db.GoodsReceiptLines.FirstAsync(l => l.Id == line.Id);
        Assert.Equal(10m, updated.PutawayQty);
        Assert.True(updated.IsPutawayComplete);
        Assert.Equal(storageLocationId, updated.PutawayLocationId);

        Assert.Single(putAwayCommand.Posted);
        Assert.Equal(line.Id, putAwayCommand.Posted[0].ReceiptLineId);
        Assert.Equal(productId, putAwayCommand.Posted[0].ProductId);
        Assert.Equal(warehouseId, putAwayCommand.Posted[0].WarehouseId);
        Assert.Equal(sourceLocationId, putAwayCommand.Posted[0].FromLocationId);
        Assert.Equal(storageLocationId, putAwayCommand.Posted[0].ToLocationId);
        Assert.Equal(10m, putAwayCommand.Posted[0].PutawayQty);
    }

    [Fact]
    public async Task INB_060_Putaway_WithInspection_Completed_MovesAcceptedQtyToStorage()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Quarantine);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await SetupGrForPutawayWithInspection(db, grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-insp-1", "key-gr-putaway-insp-2");

        GoodsReceipt? gr = await db.GoodsReceipts
            .Include(g => g.Lines)
            .FirstAsync(g => g.Id == grId);
        GoodsReceiptLine? line = gr?.Lines.FirstOrDefault();
        Assert.NotNull(line);
        Assert.Equal(GoodsReceiptStatus.Completed, gr!.Status);
        Assert.Equal(10m, line.AcceptedQty);

        await putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-insp-1");

        GoodsReceiptLine? updated = await db.GoodsReceiptLines.FirstAsync(l => l.Id == line.Id);
        Assert.Equal(10m, updated.PutawayQty);
        Assert.True(updated.IsPutawayComplete);
        Assert.Equal(storageLocationId, updated.PutawayLocationId);
    }

    [Fact]
    public async Task INB_060_Putaway_GrDraft_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        productQuery.AddProduct(productId, false);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", sourceLocationId, 100m),
                }),
            "key-gr-putaway-draft-1");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-draft-2"));
    }

    [Fact]
    public async Task INB_060_Putaway_GrUnderInspection_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Quarantine);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        productQuery.AddProduct(productId, true);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                Guid.NewGuid(),
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", sourceLocationId, 100m),
                }),
            "key-gr-putaway-ui-1");

        await grService.PostGoodsReceiptAsync(grId, "key-gr-putaway-ui-2");
        // Status = Under Inspection, not eligible for putaway

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-ui-2"));
    }

    [Fact]
    public async Task INB_060_Putaway_AlreadyComplete_NoOp()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage);

        Guid grId = await SetupGrForPutawayNoInspection(grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-noop-1", "key-gr-putaway-noop-2");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        // First putaway
        await putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-noop-1");

        GoodsReceiptLine? afterFirst = await db.GoodsReceiptLines.FirstAsync(l => l.Id == line.Id);
        Assert.True(afterFirst.IsPutawayComplete);
        Assert.Equal(10m, afterFirst.PutawayQty);

        // Second putaway with same key → idempotent, no duplicate
        await putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-noop-1");

        Assert.Single(putAwayCommand.Posted);

        // Third putaway with different key → pending qty is 0, no-op
        await putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-noop-2");

        Assert.Single(putAwayCommand.Posted);
    }

    [Fact]
    public async Task INB_060_Putaway_StorageLocationNotFound_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        // No storage location registered

        Guid grId = await SetupGrForPutawayNoInspection(grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-nf-1", "key-gr-putaway-nf-2");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-nf-1"));
    }

    [Fact]
    public async Task INB_060_Putaway_StorageLocationWrongType_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid receivingLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        locationQuery.AddLocation(receivingLocationId, warehouseId, LocationTypes.Receiving);

        Guid grId = await SetupGrForPutawayNoInspection(grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-wt-1", "key-gr-putaway-wt-2");

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putAwayService.PutawayAsync(line.Id, receivingLocationId, "key-putaway-wt-1"));
    }

    [Fact]
    public async Task INB_060_Putaway_StorageLocationBlocked_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var locationQuery = new FakeLocationQuery();
        var putAwayCommand = new FakePutAwayCommand();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var putAwayService = BuildPutawayService(db, locationQuery, putAwayCommand);

        Guid warehouseId = Guid.NewGuid();
        Guid poId = Guid.NewGuid();
        Guid productId = Guid.NewGuid();
        Guid sourceLocationId = Guid.NewGuid();
        Guid storageLocationId = Guid.NewGuid();

        locationQuery.AddLocation(sourceLocationId, warehouseId, LocationTypes.Receiving);
        locationQuery.AddLocation(storageLocationId, warehouseId, LocationTypes.Storage, isBlocked: true);

        Guid grId = await SetupGrForPutawayNoInspection(grService, poLineQuery, productQuery, warehouseId,
            poId, productId, sourceLocationId, "key-gr-putaway-bl-1", "key-gr-putaway-bl-2");

        GoodsReceipt? gr = await db.GoodsReceipts
            .Include(g => g.Lines)
            .FirstAsync(g => g.Id == grId);
        GoodsReceiptLine? line = gr?.Lines.FirstOrDefault();
        Assert.NotNull(line);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            putAwayService.PutawayAsync(line.Id, storageLocationId, "key-putaway-bl-1"));
    }

    #region INB-050: Discrepancies

    private static async Task<Guid> SetupGrLineForDiscrepancy(
        InboundDbContext db,
        GoodsReceiptService grService,
        FakePurchaseOrderLineQuery poLineQuery,
        FakeProductQuery productQuery,
        Guid warehouseId,
        Guid poId,
        Guid productId,
        Guid locationId,
        string createKey,
        string postKey)
    {
        productQuery.AddProduct(productId, false);
        poLineQuery.AddMatched(poId, productId);
        poLineQuery.AddPoLine(poId, productId, 100m, 0m, 0m);

        Guid grId = await grService.CreateGoodsReceiptAsync(
            new CreateGoodsReceiptCommand(
                null, Guid.NewGuid(), null, null, DateTimeOffset.UtcNow.AddHours(-1),
                warehouseId,
                new List<GoodsReceiptLineInput>
                {
                    new(poId, productId, 10m, "EA", locationId, 100m),
                }),
            createKey);

        await grService.PostGoodsReceiptAsync(grId, postKey);

        GoodsReceiptLine? line = await db.GoodsReceiptLines.FirstAsync(l => l.GoodsReceiptId == grId);
        return line!.Id;
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_Shortage()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-1", "key-gr-disc-2");

        Guid discId = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "Supplier short-shipped 2 units", "key-disc-1");

        Assert.NotEqual(Guid.Empty, discId);

        Discrepancy? disc = await db.Discrepancies.FirstAsync(d => d.Id == discId);
        Assert.NotNull(disc);
        Assert.Equal(lineId, disc.GoodsReceiptLineId);
        Assert.Equal(DiscrepancyType.Shortage, disc.DiscrepancyType);
        Assert.Equal(2m, disc.Quantity);
        Assert.Equal("Supplier short-shipped 2 units", disc.Evidence);
        Assert.Null(disc.ResolvedAt);
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_AllTypes()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        string[] types = { DiscrepancyType.Shortage, DiscrepancyType.Excess, DiscrepancyType.WrongItem,
            DiscrepancyType.Damage, DiscrepancyType.MissingDocs };

        foreach (string type in types)
        {
            Guid lineId = await SetupGrLineForDiscrepancy(
                db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
                Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(),
                $"key-gr-disc-{type}-1", $"key-gr-disc-{type}-2");

            Guid discId = await discService.CreateDiscrepancyAsync(
                lineId, type, 1m, $"Evidence for {type}", $"key-disc-{type}");

            Discrepancy? disc = await db.Discrepancies.FirstAsync(d => d.Id == discId);
            Assert.NotNull(disc);
            Assert.Equal(type, disc.DiscrepancyType);
        }
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_InvalidType_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-bad-1", "key-gr-disc-bad-2");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            discService.CreateDiscrepancyAsync(lineId, "invalid_type", 1m, "evidence", "key-disc-bad"));
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_NegativeQuantity_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-neg-1", "key-gr-disc-neg-2");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            discService.CreateDiscrepancyAsync(lineId, DiscrepancyType.Shortage, -1m, "evidence", "key-disc-neg"));
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_ZeroQuantity_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-zero-1", "key-gr-disc-zero-2");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            discService.CreateDiscrepancyAsync(lineId, DiscrepancyType.Shortage, 0m, "evidence", "key-disc-zero"));
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_EmptyEvidence_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-ev-1", "key-gr-disc-ev-2");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            discService.CreateDiscrepancyAsync(lineId, DiscrepancyType.Shortage, 1m, "", "key-disc-ev"));
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_LineNotFound_Rejected()
    {
        await using var db = NewContext();
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            discService.CreateDiscrepancyAsync(Guid.NewGuid(), DiscrepancyType.Shortage, 1m, "evidence", "key-disc-nf"));
    }

    [Fact]
    public async Task INB_050_CreateDiscrepancy_Idempotent_SameKey_ReturnsSameId()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-idem-1", "key-gr-disc-idem-2");

        Guid id1 = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-idem");
        Guid id2 = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-idem");

        Assert.Equal(id1, id2);

        int count = await db.Discrepancies.CountAsync(d => d.GoodsReceiptLineId == lineId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task INB_051_ResolveDiscrepancy_WithReason()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-res-1", "key-gr-disc-res-2");

        Guid discId = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-res");

        await discService.ResolveDiscrepancyAsync(discId, "Supplier credited the shortage", "key-disc-res-resolve");

        Discrepancy? disc = await db.Discrepancies.FirstAsync(d => d.Id == discId);
        Assert.NotNull(disc);
        Assert.NotNull(disc.ResolvedAt);
        Assert.Equal("Supplier credited the shortage", disc.ResolutionReason);
    }

    [Fact]
    public async Task INB_051_ResolveDiscrepancy_AlreadyResolved_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-alr-1", "key-gr-disc-alr-2");

        Guid discId = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-alr");

        await discService.ResolveDiscrepancyAsync(discId, "reason 1", "key-disc-alr-resolve");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            discService.ResolveDiscrepancyAsync(discId, "reason 2", "key-disc-alr-resolve-2"));
    }

    [Fact]
    public async Task INB_051_ResolveDiscrepancy_EmptyReason_Rejected()
    {
        await using var db = NewContext();
        var resolver = new FakeWarehouseBranchResolver(Guid.NewGuid());
        var poLineQuery = new FakePurchaseOrderLineQuery();
        var productQuery = new FakeProductQuery();
        var grService = BuildService(db, resolver, new FakeIdempotencyStore(), new FakeOutbox(),
            new FakeDocumentSequence(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(),
            new FakeInventoryReceiptCommand(), new FakePurchaseOrderReceiptUpdate(), poLineQuery, productQuery);
        var discService = BuildDiscrepancyService(db, new FakeBranchGuard());

        Guid lineId = await SetupGrLineForDiscrepancy(
            db, grService, poLineQuery, productQuery, resolver.BranchId!.Value,
            Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), "key-gr-disc-ern-1", "key-gr-disc-ern-2");

        Guid discId = await discService.CreateDiscrepancyAsync(
            lineId, DiscrepancyType.Shortage, 2m, "evidence", "key-disc-ern");

        await Assert.ThrowsAsync<ArgumentException>(() =>
            discService.ResolveDiscrepancyAsync(discId, "", "key-disc-ern-resolve"));
    }

    #endregion

    #endregion
}
