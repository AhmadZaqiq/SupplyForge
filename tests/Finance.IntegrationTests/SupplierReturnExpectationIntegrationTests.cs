using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// INB-042 integration tests for the SupplierReturnExpectation service on a
/// throwaway SQL Server database. The shared development database is never
/// modified. Requirement IDs are included in every test name (NFR-051).
/// </summary>
public sealed class SupplierReturnExpectationIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;

    public SupplierReturnExpectationIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinSrExp");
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
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;
        _db = new FinanceDbContext(options, SystemBranchScope.Create());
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

    private static SupplierReturnExpectationService BuildService(
        FinanceDbContext db, FakeIdempotencyStore idempotency, FakeAuditWriter audit, IBranchGuard guard) =>
        new(db, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(), idempotency,
            new FakeSessionFactory(), guard, audit);

    [Fact]
    public async Task INB_042_Integration_ExpectNote_PersistsExpected()
    {
        var service = BuildService(_db, new FakeIdempotencyStore(), new FakeAuditWriter(), new FakeBranchGuard());
        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();

        var created = await service.ExpectNoteAsync(
            supplierReturnId, Guid.NewGuid(), branchId, Guid.NewGuid(), DateTimeOffset.UtcNow, "corr-int");

        Assert.True(created);
        var row = await _db.SupplierReturnExpectations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(supplierReturnId, row.SupplierReturnId);
        Assert.Equal(branchId, row.BranchId);
        Assert.Equal(SupplierReturnExpectationStatus.Expected, row.Status);
    }

    [Fact]
    public async Task INB_042_Integration_DuplicateDelivery_NoSecondRow()
    {
        var idempotency = new FakeIdempotencyStore();
        var service = BuildService(_db, idempotency, new FakeAuditWriter(), new FakeBranchGuard());
        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var shippedAt = DateTimeOffset.UtcNow;

        var first = await service.ExpectNoteAsync(supplierReturnId, supplierId, branchId, warehouseId, shippedAt, "c");
        var second = await service.ExpectNoteAsync(supplierReturnId, supplierId, branchId, warehouseId, shippedAt, "c");

        Assert.True(first);
        Assert.False(second);
        Assert.Single(await _db.SupplierReturnExpectations.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task INB_042_Integration_BranchIsolation_OutOfScopeRejected()
    {
        // A branch guard that only allows branch A must reject a return in branch B.
        var allowedBranch = Guid.NewGuid();
        var guard = new SingleBranchGuard(allowedBranch);
        var service = BuildService(_db, new FakeIdempotencyStore(), new FakeAuditWriter(), guard);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ExpectNoteAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "c"));

        // And the same-branch call succeeds.
        var created = await service.ExpectNoteAsync(
            Guid.NewGuid(), Guid.NewGuid(), allowedBranch, Guid.NewGuid(), DateTimeOffset.UtcNow, "c");
        Assert.True(created);
    }

    [Fact]
    public async Task INB_042_Integration_UniqueConstraint_BlocksDuplicateSupplierReturn()
    {
        // Even bypassing the idempotency store, the DB unique index on
        // SupplierReturnId prevents a second expectation row.
        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var first = new SupplierReturnExpectation
        {
            Id = Guid.NewGuid(),
            SupplierReturnId = supplierReturnId,
            SupplierId = Guid.NewGuid(),
            BranchId = branchId,
            WarehouseId = Guid.NewGuid(),
            ShippedAt = DateTimeOffset.UtcNow,
            Status = SupplierReturnExpectationStatus.Expected,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.SupplierReturnExpectations.Add(first);
        await _db.SaveChangesAsync();

        var second = new SupplierReturnExpectation
        {
            Id = Guid.NewGuid(),
            SupplierReturnId = supplierReturnId,
            SupplierId = Guid.NewGuid(),
            BranchId = branchId,
            WarehouseId = Guid.NewGuid(),
            ShippedAt = DateTimeOffset.UtcNow,
            Status = SupplierReturnExpectationStatus.Expected,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.SupplierReturnExpectations.Add(second);

        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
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

    private sealed class SingleBranchGuard(Guid allowed) : IBranchGuard
    {
        public void RequireAccess(Guid branchId)
        {
            if (branchId != allowed)
            {
                throw new UnauthorizedAccessException("out of scope");
            }
        }

        public bool TryRequireAccess(Guid branchId) => branchId == allowed;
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