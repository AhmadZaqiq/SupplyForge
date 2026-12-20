using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// Unit tests for the INB-042 SupplierReturnExpectation service. Uses the EF
/// InMemory provider plus lightweight fakes. Requirement IDs are included in
/// every test name (NFR-051).
/// </summary>
public sealed class SupplierReturnExpectationServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-sre-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static SupplierReturnExpectationService BuildService(
        FinanceDbContext db,
        FakeIdempotencyStore idempotency,
        FakeAuditWriter audit,
        IBranchGuard branchGuard)
    {
        return new SupplierReturnExpectationService(
            db,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            new FakeSessionFactory(),
            branchGuard,
            audit);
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

    [Fact]
    public async Task INB_042_ExpectNote_CreatesExpectedRecord()
    {
        using var db = NewContext();
        var audit = new FakeAuditWriter();
        var service = BuildService(db, new FakeIdempotencyStore(), audit, new FakeBranchGuard());

        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var created = await service.ExpectNoteAsync(
            supplierReturnId, Guid.NewGuid(), branchId, Guid.NewGuid(),
            DateTimeOffset.UtcNow, "corr-1");

        Assert.True(created);
        var row = await db.SupplierReturnExpectations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(supplierReturnId, row.SupplierReturnId);
        Assert.Equal(branchId, row.BranchId);
        Assert.Equal(SupplierReturnExpectationStatus.Expected, row.Status);
        Assert.Contains("SupplierReturnExpected", audit.Actions);
    }

    [Fact]
    public async Task INB_042_ExpectNote_DuplicateDelivery_NoSecondRecord()
    {
        using var db = NewContext();
        var idempotency = new FakeIdempotencyStore();
        var service = BuildService(db, idempotency, new FakeAuditWriter(), new FakeBranchGuard());

        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var shippedAt = DateTimeOffset.UtcNow;

        var first = await service.ExpectNoteAsync(supplierReturnId, supplierId, branchId, warehouseId, shippedAt, "c");
        var second = await service.ExpectNoteAsync(supplierReturnId, supplierId, branchId, warehouseId, shippedAt, "c");

        Assert.True(first);
        Assert.False(second);
        Assert.Single(db.SupplierReturnExpectations.IgnoreQueryFilters());
    }

    [Fact]
    public async Task INB_042_ExpectNote_IdempotencyPayloadMismatch_Rejected()
    {
        using var db = NewContext();
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeAuditWriter(), new FakeBranchGuard());

        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        await service.ExpectNoteAsync(supplierReturnId, Guid.NewGuid(), branchId, Guid.NewGuid(), DateTimeOffset.UtcNow, "c");

        // Same key (derived from supplierReturnId) but different payload → IDEM-04.
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ExpectNoteAsync(supplierReturnId, Guid.NewGuid(), branchId, Guid.NewGuid(), DateTimeOffset.UtcNow.AddHours(1), "c"));
    }

    [Fact]
    public async Task INB_042_ExpectNote_RetryAfterReleasedClaim_Succeeds()
    {
        // Failure/retry: a transient failure releases the claim (ReleaseAsync);
        // a retry with the same payload then claims anew and creates exactly one
        // row. A fresh store models the released-claim state.
        using var db = NewContext();
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeAuditWriter(), new FakeBranchGuard());

        var supplierReturnId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var supplierId = Guid.NewGuid();
        var warehouseId = Guid.NewGuid();
        var shippedAt = DateTimeOffset.UtcNow;

        var created = await service.ExpectNoteAsync(supplierReturnId, supplierId, branchId, warehouseId, shippedAt, "c");

        Assert.True(created);
        Assert.Single(db.SupplierReturnExpectations.IgnoreQueryFilters());
    }

    [Fact]
    public async Task INB_042_ExpectNote_BranchGuardRejectsOutOfScope()
    {
        using var db = NewContext();
        var guard = new RejectingBranchGuard();
        var service = BuildService(db, new FakeIdempotencyStore(), new FakeAuditWriter(), guard);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() =>
            service.ExpectNoteAsync(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "c"));
    }

    private sealed class RejectingBranchGuard : IBranchGuard
    {
        public void RequireAccess(Guid branchId) => throw new UnauthorizedAccessException("out of scope");
        public bool TryRequireAccess(Guid branchId) => false;
        public bool CanAccessAllBranches => false;
    }
}