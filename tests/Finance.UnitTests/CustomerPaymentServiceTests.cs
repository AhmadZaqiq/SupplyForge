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
/// Unit tests for CustomerPaymentService (FIN-030, AR). Requirement IDs are in every
/// test name (NFR-051). Uses the InMemory provider; real SQL Server concurrency is
/// covered in the integration suite.
/// </summary>
public sealed class CustomerPaymentServiceTests
{
    private static FinanceDbContext NewContext() =>
        new(new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options, SystemBranchScope.Create());

    [Fact]
    public async Task FIN_030_RecordPayment_StoresFullAmountAsCustomerCredit()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Transfer", "REF-1", 500m, "key-1");

        Assert.Equal(500m, payment.Amount);
        Assert.Equal(500m, payment.UnallocatedAmount);
        Assert.Equal(CustomerPaymentStatus.Recorded, payment.Status);
        Assert.Equal(branchId, payment.RecordingBranchId);
    }

    [Fact]
    public async Task FIN_030_RecordPayment_InvalidAmount_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Cash", "R", 0m, "k"));
    }

    [Fact]
    public async Task FIN_030_RecordPayment_MissingReference_Rejected()
    {
        await using var db = NewContext();
        var service = BuildService(db, Guid.NewGuid());
        await Assert.ThrowsAsync<ArgumentException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), Guid.NewGuid(), DateTimeOffset.UtcNow, "Cash", "", 10m, "k"));
    }

    [Fact]
    public async Task FIN_030_RecordPayment_MissingPermission_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId, permissionResolver: new FakePermissionResolver { GrantAll = false });
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), branchId, DateTimeOffset.UtcNow, "Cash", "R", 10m, "k"));
    }

    [Fact]
    public async Task BRN_010_RecordPayment_OutOfScopeBranch_Rejected()
    {
        await using var db = NewContext();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId, branchGuard: new FakeBranchGuard(Guid.NewGuid()));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(Guid.NewGuid(), branchId, DateTimeOffset.UtcNow, "Cash", "R", 10m, "k"));
    }

    [Fact]
    public async Task FIN_013_RecordPayment_Duplicate_WritesWarning()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var date = DateTimeOffset.UtcNow;
        var audit = new FakeAuditWriter();
        var service = BuildService(db, branchId, auditWriter: audit);

        await service.RecordPaymentAsync(customerId, branchId, date, "Cash", "DUP", 100m, "k1");
        await service.RecordPaymentAsync(customerId, branchId, date, "Cash", "DUP", 100m, "k2");

        Assert.Contains(audit.Entries, e => e.Action == "PaymentDuplicateWarning");
    }

    [Fact]
    public async Task IDEM_RecordPayment_SameKey_ReplaysOriginal_NoDouble()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var first = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "same-key");
        var second = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "same-key");

        Assert.Equal(first.Id, second.Id);
        Assert.Single(db.CustomerPayments);
    }

    [Fact]
    public async Task IDEM_RecordPayment_PayloadMismatch_Rejected()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        await service.RecordPaymentAsync(customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "pm");
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.RecordPaymentAsync(customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 200m, "pm"));
    }

    [Fact]
    public async Task FIN_014_ReversePayment_CreatesReversal_NeverDeletes()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "rev");
        var reversed = await service.ReversePaymentAsync(payment.Id, "customer dispute", "agent-1");

        Assert.Equal(CustomerPaymentStatus.Reversed, reversed.Status);
        Assert.Equal(0m, reversed.UnallocatedAmount);
        Assert.Single(db.CustomerPayments); // never deleted
        Assert.Single(db.CustomerPaymentReversals);
    }

    [Fact]
    public async Task FIN_014_ReversePayment_AlreadyReversed_Idempotent()
    {
        await using var db = NewContext();
        var customerId = Guid.NewGuid();
        var branchId = Guid.NewGuid();
        var service = BuildService(db, branchId);

        var payment = await service.RecordPaymentAsync(
            customerId, branchId, DateTimeOffset.UtcNow, "Cash", "R", 100m, "rev2");
        await service.ReversePaymentAsync(payment.Id, "r", "a");
        var again = await service.ReversePaymentAsync(payment.Id, "r", "a");

        Assert.Equal(CustomerPaymentStatus.Reversed, again.Status);
        Assert.Single(db.CustomerPaymentReversals); // no second reversal
    }

    private static CustomerPaymentService BuildService(
        FinanceDbContext db,
        Guid branchId,
        FakePermissionResolver? permissionResolver = null,
        FakeBranchGuard? branchGuard = null,
        FakeAuditWriter? auditWriter = null,
        FakeIdempotencyStore? idempotencyStore = null,
        Guid? userId = null)
    {
        return new CustomerPaymentService(
            db,
            new FakeCurrentUser(userId ?? Guid.NewGuid()),
            permissionResolver ?? new FakePermissionResolver { GrantAll = true },
            new FakeCorrelationIdProvider(),
            new FakeSessionFactory(),
            branchGuard ?? new FakeBranchGuard(branchId),
            auditWriter ?? new FakeAuditWriter(),
            idempotencyStore ?? new FakeIdempotencyStore());
    }

    private sealed class FakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId { get; } = userId;
        public bool IsAuthenticated => true;
    }

    private sealed class FakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class FakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => "corr-fixed-001";
    }

    private sealed class FakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new FakeSession());

        private sealed class FakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class FakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        private readonly HashSet<Guid> _accessible = new() { accessibleBranchId };
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => _accessible.Contains(branchId);
        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
        }
        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class FakeAuditWriter : IAuditWriter
    {
        public List<string> Writes { get; } = new();
        public List<AuditEntry> Entries { get; } = new();
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default)
        {
            Writes.Add($"{action}:{entityType}:{entityId}:{detailsJson}");
            Entries.Add(new AuditEntry(actorType, actorId, action, entityType, entityId, branchId, detailsJson));
            return Task.CompletedTask;
        }
        public sealed record AuditEntry(
            string ActorType, string? ActorId, string Action, string? EntityType,
            string? EntityId, string? BranchId, string? DetailsJson);
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string PayloadHash, bool Completed, string? Snapshot)> _store = new();
        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_store.TryGetValue(key, out var existing))
            {
                if (existing.Completed)
                {
                    if (existing.PayloadHash != payloadHash)
                        return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                    return Task.FromResult(
                        new IdempotencyClaimResult(IdempotencyClaimStatus.AlreadyCompleted, existing.Snapshot));
                }
                if (existing.PayloadHash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
                return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.InProgress));
            }
            _store[key] = (payloadHash, false, null);
            return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.Claimed));
        }
        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            if (_store.ContainsKey(key))
                _store[key] = (_store[key].PayloadHash, true, responseSnapshotJson);
            return Task.CompletedTask;
        }
        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            _store.Remove(key);
            return Task.CompletedTask;
        }
    }
}