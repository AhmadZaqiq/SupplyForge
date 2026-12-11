using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.Sales.Contracts;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Shipping.IntegrationTests;

/// <summary>Branch-scope fake: explicit branch list (fail-closed when empty).</summary>
internal sealed class TestScope : ICurrentBranchScope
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

/// <summary>Guard fake mirroring the real BRN-012 fail-closed semantics.</summary>
internal sealed class TestBranchGuard(TestScope scope) : IBranchGuard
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

/// <summary>Anonymous user (consumer/worker context).</summary>
internal sealed class TestCurrentUser : ICurrentUser
{
    public Guid? UserId => null;

    public bool IsAuthenticated => false;
}

internal sealed class TestAuditWriter : IAuditWriter
{
    public List<string> Actions { get; } = [];

    public Task WriteAsync(string actorType, string? actorId, string action, string? entityType,
        string? entityId, string? branchId, string? detailsJson, CancellationToken ct = default)
    {
        Actions.Add(action);
        return Task.CompletedTask;
    }
}

internal sealed class TestSessionFactory : IDbSessionFactory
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

internal sealed class TestIdempotencyStore : IIdempotencyStore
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

/// <summary>Records SHP-031 status advances instead of touching Sales tables.</summary>
internal sealed class FakeSalesStatusCommand : ISalesOrderStatusCommand
{
    public List<(Guid SalesOrderId, string TargetStatus)> Calls { get; } = [];

    public Task AdvanceFulfillmentStatusAsync(
        Guid salesOrderId, string targetStatus, string idempotencyKey,
        CancellationToken cancellationToken = default)
    {
        Calls.Add((salesOrderId, targetStatus));
        return Task.CompletedTask;
    }
}

/// <summary>Sales query fake with a settable order status (SHP-031 checks).</summary>
internal sealed class FakeSalesQuery : ISalesOrderQuery
{
    public string Status { get; set; } = "Shipped";

    public Task<SalesOrderSummaryDto?> GetSalesOrderAsync(
        Guid salesOrderId, CancellationToken cancellationToken = default) =>
        Task.FromResult<SalesOrderSummaryDto?>(
            new SalesOrderSummaryDto(salesOrderId, "SO-1", Guid.Empty, Guid.Empty, Status, 0m));

    public Task<SalesOrderDetailDto?> GetSalesOrderDetailAsync(
        Guid salesOrderId, CancellationToken cancellationToken = default) =>
        Task.FromResult<SalesOrderDetailDto?>(null);
}
