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

namespace SupplyForge.Inbound.IntegrationTests;

/// <summary>
/// Integration tests for SupplierReturn using a throwaway SQL Server database
/// per test class — the shared development database is never modified.
/// Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class SupplierReturnIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private InboundDbContext _db = null!;
    private SupplierReturnService _service = null!;
    private FakeSupplierReturnCommand _supplierReturn = null!;

    public SupplierReturnIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("InboundSr");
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
        var options = new DbContextOptionsBuilder<InboundDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", InboundDbContext.Schema))
            .Options;
        _db = new InboundDbContext(options, SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _supplierReturn = new FakeSupplierReturnCommand();
        _service = new SupplierReturnService(
            _db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            new FakeIdempotencyStore(),
            new FakeOutbox(),
            new FakeSessionFactory(),
            new FakeBranchGuard(),
            new FakeAuditWriter(),
            _supplierReturn);
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private async Task<(Guid BranchId, Guid WarehouseId, Guid LineId, Guid ProductId, Guid LocationId, Guid SupplierId)> SeedReceiptLine()
    {
        var branchId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var grId = Guid.NewGuid();
        var lineId = Guid.NewGuid();
        var productId = Guid.NewGuid();
        var locationId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();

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
            UnitCost = 5m,
            LocationId = locationId,
            Unit = "ea",
        });
        _db.GoodsReceipts.Add(gr);
        await _db.SaveChangesAsync();
        return (branchId, warehouseId, lineId, productId, locationId, supplierId);
    }

    [Fact]
    public async Task INB_040_Integration_CreateReturn_PersistsDraft()
    {
        var (_, warehouseId, lineId, productId, locationId, supplierId) = await SeedReceiptLine();

        var returnId = await _service.CreateReturnAsync(
            supplierId: supplierId,
            warehouseId: warehouseId,
            reason: "damaged",
            lines: new[] { new SupplierReturnLineInput(lineId, productId, 2m, locationId, 5m) },
            idempotencyKey: "key-create-int");

        var ret = await _db.SupplierReturns.Include(r => r.Lines).FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Draft, ret.Status);
        Assert.Single(ret.Lines);
        Assert.Equal(2m, ret.Lines.First().Quantity);
        Assert.Empty(_supplierReturn.Posted);
    }

    [Fact]
    public async Task INB_041_Integration_ShipReturn_PostsMovement_AndPersistsShipped()
    {
        var (branchId, warehouseId, lineId, productId, locationId, supplierId) = await SeedReceiptLine();

        var returnId = await _service.CreateReturnAsync(
            supplierId, warehouseId, "damaged",
            new[] { new SupplierReturnLineInput(lineId, productId, 2m, locationId, 5m) }, "key-create");

        await _service.ShipReturnAsync(returnId, "key-ship");

        var ret = await _db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Shipped, ret.Status);
        Assert.NotNull(ret.ShippedAt);
        var posted = Assert.Single(_supplierReturn.Posted);
        Assert.Equal(productId, posted.ProductId);
        Assert.Equal(warehouseId, posted.WarehouseId);
        Assert.Equal(locationId, posted.LocationId);
        Assert.Equal(branchId, posted.BranchId);
        Assert.Equal(2m, posted.Qty);
    }

    [Fact]
    public async Task INB_040_Integration_ConfirmAndClose_Lifecycle()
    {
        var (_, warehouseId, lineId, productId, locationId, supplierId) = await SeedReceiptLine();

        var returnId = await _service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, locationId, 5m) }, "k1");
        await _service.ShipReturnAsync(returnId, "ship");
        await _service.ConfirmBySupplierAsync(returnId, "confirm");
        await _service.CloseReturnAsync(returnId, "close");

        var ret = await _db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Closed, ret.Status);
        Assert.NotNull(ret.ConfirmedAt);
    }

    [Fact]
    public async Task INB_040_Integration_CancelReturn_Draft()
    {
        var (_, warehouseId, lineId, productId, locationId, supplierId) = await SeedReceiptLine();

        var returnId = await _service.CreateReturnAsync(
            supplierId, warehouseId, "r",
            new[] { new SupplierReturnLineInput(lineId, productId, 1m, locationId, 5m) }, "k1");
        await _service.CancelReturnAsync(returnId, "cancel");

        var ret = await _db.SupplierReturns.FirstAsync(r => r.Id == returnId);
        Assert.Equal(SupplierReturnStatus.Cancelled, ret.Status);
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
}