using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Shipping.Domain;
using SupplyForge.Shipping.Infrastructure;
using SupplyForge.Shipping.Infrastructure.Data;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>
/// Integration tests for shipment creation from a Fulfillment dispatch
/// (SHP-010) on real SQL Server throwaway databases: persistence with lines,
/// duplicate-delivery idempotency, conflicting-payload rejection, poison
/// version rejection and branch isolation (BRN-011/012). Requirement IDs are
/// in every test name (NFR-051).
/// </summary>
public sealed class ShipmentCreationIntegrationTests : IAsyncLifetime
{
    private static readonly Guid BranchA = Guid.Parse("11111111-1111-4111-8111-111111111111");
    private static readonly Guid BranchB = Guid.Parse("22222222-2222-4222-8222-222222222222");
    private static readonly Guid SalesOrderId = Guid.Parse("33333333-3333-4333-8333-333333333333");
    private static readonly Guid CustomerId = Guid.Parse("44444444-4444-4444-8444-444444444444");
    private static readonly Guid FulfillmentOrderId = Guid.Parse("55555555-5555-4555-8555-555555555555");
    private static readonly Guid CarrierId = Guid.Parse("66666666-6666-4666-8666-666666666666");
    private static readonly Guid Line1 = Guid.Parse("77777777-7777-4777-8777-777777777777");
    private static readonly Guid Line2 = Guid.Parse("88888888-8888-4888-8888-888888888888");
    private static readonly Guid Product1 = Guid.Parse("99999999-9999-4999-8999-999999999999");
    private static readonly Guid Product2 = Guid.Parse("aaaaaaaa-aaaa-4aaa-8aaa-aaaaaaaaaaaa");
    private static readonly DateTimeOffset OccurredAt = new(2026, 12, 11, 9, 30, 0, TimeSpan.Zero);

    private readonly string _dbName;
    private ShippingDbContext _db = null!;

    public ShipmentCreationIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Shipping");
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
        _db = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchA, BranchB));
        await _db.Database.MigrateAsync();
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private ShipmentDispatchCommand NewCommand(
        Guid? dispatchId = null,
        string? trackingNumber = "TRK-1",
        int version = 1,
        Guid? branchId = null) =>
        new(
            version,
            dispatchId ?? Guid.NewGuid(),
            SalesOrderId,
            branchId ?? BranchA,
            CustomerId,
            FulfillmentOrderId,
            CarrierId,
            trackingNumber,
            OccurredAt,
            [
                new ShipmentDispatchLine(Line1, Product1, 3m),
                new ShipmentDispatchLine(Line2, Product2, 2m),
            ]);

    private ShipmentService BuildService(ShippingDbContext db, TestScope scope) =>
        new(
            db,
            new TestBranchGuard(scope),
            new TestCurrentUser(),
            new TestIdempotencyStore(),
            new TestAuditWriter(),
            new TestSessionFactory(),
            TimeProvider.System);

    private ShipmentService BuildService(TestScope scope) => BuildService(_db, scope);

    [Fact]
    public async Task SHP_010_Integration_CreateFromDispatch_PersistsShipmentWithLines()
    {
        var service = BuildService(new TestScope(BranchA));
        var command = NewCommand();

        Guid shipmentId = await service.CreateFromDispatchAsync(command);

        var shipment = await _db.Shipments
            .IgnoreQueryFilters()
            .Include(s => s.Lines)
            .SingleAsync(s => s.Id == shipmentId);
        Assert.Equal(command.DispatchId, shipment.DispatchId);
        Assert.Equal(SalesOrderId, shipment.SalesOrderId);
        Assert.Equal(BranchA, shipment.BranchId);
        Assert.Equal(CustomerId, shipment.CustomerId);
        Assert.Equal(FulfillmentOrderId, shipment.FulfillmentOrderId);
        Assert.Equal(CarrierId, shipment.CarrierId);
        Assert.Equal("TRK-1", shipment.TrackingNumber);
        Assert.Equal(ShipmentStatus.Created, shipment.Status);
        Assert.Equal(OccurredAt, shipment.DispatchedAt);
        Assert.Equal(2, shipment.Lines.Count);
        Assert.Contains(shipment.Lines, l => l.SalesOrderLineId == Line1 && l.Qty == 3m);
        Assert.Contains(shipment.Lines, l => l.SalesOrderLineId == Line2 && l.Qty == 2m);

        var query = new ShipmentQueryService(_db);
        var dto = await query.GetShipmentAsync(shipmentId);
        Assert.NotNull(dto);
        Assert.Equal("Created", dto!.Status);
        Assert.Equal(2, dto.Lines.Count);
    }

    [Fact]
    public async Task SHP_010_Integration_DuplicateDispatchEvent_ReturnsExistingSingleShipment()
    {
        var service = BuildService(new TestScope(BranchA));
        var command = NewCommand();

        Guid first = await service.CreateFromDispatchAsync(command);
        Guid second = await service.CreateFromDispatchAsync(command);

        Assert.Equal(first, second);
        Assert.Equal(1, await _db.Shipments.IgnoreQueryFilters()
            .CountAsync(s => s.DispatchId == command.DispatchId));
    }

    [Fact]
    public async Task SHP_010_Integration_ConflictingPayloadForSameDispatch_Rejected()
    {
        var service = BuildService(new TestScope(BranchA));
        var command = NewCommand();
        Guid dispatchId = command.DispatchId;
        await service.CreateFromDispatchAsync(command);

        var conflicting = NewCommand(dispatchId, trackingNumber: "TRK-OTHER");
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateFromDispatchAsync(conflicting));

        Assert.Contains("Conflicting payload", ex.Message);
        Assert.Equal(1, await _db.Shipments.IgnoreQueryFilters()
            .CountAsync(s => s.DispatchId == dispatchId));
    }

    [Fact]
    public async Task SHP_010_Integration_UnsupportedPayloadVersion_RejectedAsPoison()
    {
        var service = BuildService(new TestScope(BranchA));

        var ex = await Assert.ThrowsAsync<InvalidOperationException>(
            () => service.CreateFromDispatchAsync(NewCommand(version: 2)));

        Assert.Contains("Unsupported ShipmentDispatched payload version", ex.Message);
        Assert.Equal(0, await _db.Shipments.IgnoreQueryFilters().CountAsync());
    }

    [Fact]
    public async Task SHP_010_BRN_012_Integration_ShipmentInvisibleOutsideBranchScope()
    {
        var serviceA = BuildService(new TestScope(BranchA));
        Guid shipmentId = await serviceA.CreateFromDispatchAsync(NewCommand());

        // Read under branch B: the shipment does not exist there (404 semantics).
        await using var dbB = new ShippingDbContext(
            ThrowawayDatabase.Shipping(_dbName), new TestScope(BranchB));
        var queryB = new ShipmentQueryService(dbB);
        Assert.Null(await queryB.GetShipmentAsync(shipmentId));
        Assert.Empty(await queryB.GetShipmentsBySalesOrderAsync(SalesOrderId));

        // Create under branch B for a branch-A payload: fail-closed guard.
        var serviceB = BuildService(dbB, new TestScope(BranchB));
        await Assert.ThrowsAsync<BranchNotFoundException>(
            () => serviceB.CreateFromDispatchAsync(NewCommand()));
    }

    [Fact]
    public async Task SHP_010_Integration_MultipleShipmentsPerSalesOrder_Allowed()
    {
        var service = BuildService(new TestScope(BranchA));

        await service.CreateFromDispatchAsync(NewCommand());
        await service.CreateFromDispatchAsync(NewCommand());

        var query = new ShipmentQueryService(_db);
        var shipments = await query.GetShipmentsBySalesOrderAsync(SalesOrderId);
        Assert.Equal(2, shipments.Count);
    }

    private sealed class TestScope : ICurrentBranchScope
    {
        private readonly Guid[] _branchIds;

        public TestScope(params Guid[] branchIds) => _branchIds = branchIds;

        public IReadOnlyList<Guid> BranchIds => _branchIds;

        public IReadOnlyList<Guid> GetAccessibleBranchIds() => _branchIds;

        public bool IsCompanyWide => false;

        public bool IsSystem => false;

        public bool HasNoBranchAccess => _branchIds.Length == 0;

        public bool CanAccess(Guid branchId) => _branchIds.Contains(branchId);
    }

    private sealed class TestBranchGuard(TestScope scope) : IBranchGuard
    {
        public void RequireAccess(Guid branchId)
        {
            if (!scope.CanAccess(branchId))
            {
                throw new BranchNotFoundException(
                    $"Branch {branchId} was not found in the caller's scope (BRN-012).");
            }
        }

        public bool TryRequireAccess(Guid branchId) => scope.CanAccess(branchId);

        public bool CanAccessAllBranches => scope.IsSystem || scope.IsCompanyWide;
    }

    private sealed class TestCurrentUser : ICurrentUser
    {
        public Guid? UserId => null;

        public bool IsAuthenticated => false;
    }

    private sealed class TestAuditWriter : IAuditWriter
    {
        public List<string> Actions { get; } = [];

        public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }
    }

    private sealed class TestSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken ct = default) =>
            Task.FromResult<IDbSession>(new TestSession());

        private sealed class TestSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken ct = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken ct = default) => Task.CompletedTask;
        }
    }

    private sealed class TestIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, bool Completed)> _store = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string hash, CancellationToken ct = default)
        {
            if (_store.TryGetValue(key, out var e))
            {
                if (e.Completed && e.Hash == hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted));
                }
                if (e.Hash != hash)
                {
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                }
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (hash, false);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }

        public Task CompleteAsync(string key, string? snapshot, CancellationToken ct = default)
        {
            if (_store.ContainsKey(key))
            {
                _store[key] = (_store[key].Hash, true);
            }
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken ct = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}
