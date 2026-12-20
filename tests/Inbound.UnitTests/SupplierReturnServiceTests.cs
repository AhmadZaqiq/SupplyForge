using Microsoft.EntityFrameworkCore;
using SupplyForge.Inbound.Domain;
using SupplyForge.Inbound.Infrastructure.Data;
using SupplyForge.Inbound.Infrastructure.Services;
using SupplyForge.Inventory.Contracts.Receipt;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Inbound.UnitTests;

/// <summary>
/// Unit tests for the SupplierReturn domain service (INB-039, INB-040, INB-041,
/// INB-042). Uses the EF InMemory provider plus lightweight fakes for the
/// Inventory R contract. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class SupplierReturnServiceTests
{
    private static InboundDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseInMemoryDatabase($"inbound-sr-{Guid.NewGuid():N}")
            .Options;
        return new InboundDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierReturnService BuildService(
        InboundDbContext db,
        FakeIdempotencyStore idempotency,
        FakeOutbox outbox,
        FakeAuditWriter audit,
        FakeSessionFactory sessionFactory,
        FakeBranchGuard branchGuard,
        FakeSupplierReturnCommand supplierReturn)
    {
        return new SupplierReturnService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            outbox,
            sessionFactory,
            branchGuard,
            audit,
            supplierReturn);
    }

    private static (Guid BranchId, Guid WarehouseId, Guid LineId, Guid ProductId, Guid SupplierId, decimal UnitCost) SeedReceiptLine(InboundDbContext db)
    {
        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var grId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var unitCost = 5m;

        var gr = new GoodsReceipt
        {
            Id = grId,
            BranchId = branchId,
            Status = GoodsReceiptStatus.Completed,
            SupplierId = supplierId,
            WarehouseId = warehouseId,
            DeliveredAt = DateTimeOffset.UtcNow,
        };
        gr.Lines.Add(new GoodsReceiptLine
        {
            Id = lineId,
            GoodsReceiptId = grId,
            ProductId = productId,
            ReceivedQty = 10m,
            RejectedQty = 2m,
            AcceptedQty = 8m,
            InspectedQty = 10m,
            UnitCost = unitCost,
            LocationId = Guid.NewGuid(),
            Unit = "ea",
        });
        db.GoodsReceipts.Add(gr);
        db.SaveChanges();
        return (branchId, warehouseId, lineId, productId, supplierId, unitCost);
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

    private sealed class FakeSupplierReturnCommand : ISupplierReturnCommand
    {
        public List<(Guid ReturnId, Guid LineId, Guid ProductId, Guid WarehouseId, Guid LocationId, Guid BranchId, decimal Qty, decimal UnitCost, string IdempotencyKey)> Posted { get; } = new();

        public Task PostReturnAsync(
            Guid supplierReturnId,
            Guid supplierReturnLineId,
            Guid productId,
            Guid warehouseId,
            Guid fromLocationId,
            Guid branchId,
            decimal returnQty,
            decimal unitCost,
            string idempotencyKey,
            string? correlationId = null,
            CancellationToken cancellationToken = default)
        {
            Posted.Add((supplierReturnId, supplierReturnLineId, productId, warehouseId, fromLocationId, branchId, returnQty, unitCost, idempotencyKey));
            return Task.CompletedTask;
        }
    }

    #endregion

    [Fact]
    public async Task INB_040_CreateReturn_Draft_WithLines()
    {
        using var db = NewContext();
        var (branchId, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var outbox = new FakeOutbox();
        var audit = new FakeAuditWriter();
        var supplierReturn = new FakeSupplierReturnCommand();
        var service = BuildService(db, idempotency, outbox, audit, new FakeSessionFactory(), new FakeBranchGuard(), supplierReturn);

        var returnId = await service.CreateReturnAsync(
            supplierId: supplierId,
            warehouseId: warehouseId,
            reason: "damaged goods",
            lines: new[] { new SupplierReturnLineInput(lineId, productId, 2m, Guid.NewGuid(), unitCost) },
            idempotencyKey: "key-create-1");

        var ret = await db.SupplierReturns.Include(r => r.Lines).FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Draft, ret.Status);
        Assert.Equal(branchId, ret.BranchId);
        Assert.Single(ret.Lines);
        Assert.Equal(2m, ret.Lines.First().Quantity);
        Assert.Empty(supplierReturn.Posted);
        Assert.Contains("SupplierReturnCreated", audit.Actions);
    }

    [Fact]
    public async Task INB_040_CreateReturn_IdempotentReplay_NoDuplicate()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var service = BuildService(db, idempotency, new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var input = new[] { new SupplierReturnLineInput(lineId, productId, 2m, Guid.NewGuid(), unitCost) };
        var id1 = await service.CreateReturnAsync(supplierId, warehouseId, "reason", input, "key-dup");
        var id2 = await service.CreateReturnAsync(supplierId, warehouseId, "reason", input, "key-dup");

        Assert.Equal(id1, id2);
        Assert.Single(db.SupplierReturns);
    }

    [Fact]
    public async Task INB_040_CreateReturn_RejectsEmptyReason()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateReturnAsync(
            supplierId, warehouseId, "", new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k"));
    }

    [Fact]
    public async Task INB_040_CreateReturn_RejectsNonPositiveQuantity()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        await Assert.ThrowsAsync<ArgumentException>(() => service.CreateReturnAsync(
            supplierId, warehouseId, "reason", new[] { new SupplierReturnLineInput(lineId, productId, 0m, Guid.NewGuid(), unitCost) }, "k"));
    }

    [Fact]
    public async Task INB_041_ShipReturn_PostsMovement_AndPublishesEvent()
    {
        using var db = NewContext();
        var (branchId, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var outbox = new FakeOutbox();
        var audit = new FakeAuditWriter();
        var supplierReturn = new FakeSupplierReturnCommand();
        var service = BuildService(db, idempotency, outbox, audit, new FakeSessionFactory(), new FakeBranchGuard(), supplierReturn);

        var locationId = Guid.NewGuid();
        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "damaged",
            new[] { new SupplierReturnLineInput(lineId, productId, 2m, locationId, unitCost) }, "key-create");

        await service.ShipReturnAsync(returnId, "key-ship");

        var ret = await db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Shipped, ret.Status);
        Assert.NotNull(ret.ShippedAt);
        var posted = Assert.Single(supplierReturn.Posted);
        Assert.Equal(productId, posted.ProductId);
        Assert.Equal(warehouseId, posted.WarehouseId);
        Assert.Equal(locationId, posted.LocationId);
        Assert.Equal(branchId, posted.BranchId);
        Assert.Equal(2m, posted.Qty);
        Assert.Equal(unitCost, posted.UnitCost);
        Assert.Contains("SupplierReturnPosted", outbox.Events.Select(e => e.EventType));
        Assert.Contains("SupplierReturnShipped", audit.Actions);
    }

    [Fact]
    public async Task INB_041_ShipReturn_IdempotentReplay_NoDoublePost()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var supplierReturn = new FakeSupplierReturnCommand();
        var service = BuildService(db, idempotency, new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), supplierReturn);

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");

        await service.ShipReturnAsync(returnId, "ship");
        await service.ShipReturnAsync(returnId, "ship");

        Assert.Single(supplierReturn.Posted);
    }

    [Fact]
    public async Task INB_040_ShipReturn_RejectsAlreadyShipped()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var service = BuildService(db, idempotency, new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");
        await service.ShipReturnAsync(returnId, "ship");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.ShipReturnAsync(returnId, "ship-again"));
    }

    [Fact]
    public async Task INB_040_ConfirmBySupplier_Shipped_ToConfirmed()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var idempotency = new FakeIdempotencyStore();
        var audit = new FakeAuditWriter();
        var service = BuildService(db, idempotency, new FakeOutbox(), audit, new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");
        await service.ShipReturnAsync(returnId, "ship");

        await service.ConfirmBySupplierAsync(returnId, "confirm");

        var ret = await db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.ConfirmedBySupplier, ret.Status);
        Assert.NotNull(ret.ConfirmedAt);
        Assert.Contains("SupplierReturnConfirmed", audit.Actions);
    }

    [Fact]
    public async Task INB_040_CloseReturn_Confirmed_ToClosed()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");
        await service.ShipReturnAsync(returnId, "ship");
        await service.ConfirmBySupplierAsync(returnId, "confirm");

        await service.CloseReturnAsync(returnId, "close");

        var ret = await db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Closed, ret.Status);
    }

    [Fact]
    public async Task INB_040_CancelReturn_Draft_ToCancelled()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");

        await service.CancelReturnAsync(returnId, "cancel");

        var ret = await db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Cancelled, ret.Status);
    }

    [Fact]
    public async Task INB_040_CancelReturn_RejectsShipped()
    {
        using var db = NewContext();
        var (_, warehouseId, lineId, productId, supplierId, unitCost) = SeedReceiptLine(db);
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeOutbox(), new FakeAuditWriter(), new FakeSessionFactory(), new FakeBranchGuard(), new FakeSupplierReturnCommand());

        var returnId = await service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, Guid.NewGuid(), unitCost) }, "k1");
        await service.ShipReturnAsync(returnId, "ship");

        await Assert.ThrowsAsync<InvalidOperationException>(() => service.CancelReturnAsync(returnId, "cancel"));
    }
}