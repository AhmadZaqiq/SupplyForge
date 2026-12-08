using Microsoft.EntityFrameworkCore;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.UnitTests;

/// <summary>
/// MOD-11…15 / FIN-041 unit tests for the credit exposure service. Uses the EF
/// InMemory provider plus lightweight fakes. Requirement IDs are included in
/// every test name (NFR-051).
/// </summary>
public sealed class CreditExposureServiceTests
{
    private static FinanceDbContext NewContext()
    {
        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseInMemoryDatabase($"finance-credit-{Guid.NewGuid():N}")
            .Options;
        return new FinanceDbContext(options, SystemBranchScope.Create());
    }

    private static CreditExposureService BuildService(
        FinanceDbContext db,
        FakeCustomerQuery customerQuery,
        FakeIdempotencyStore idempotency,
        FakeAuditWriter audit)
    {
        return new CreditExposureService(
            db,
            customerQuery,
            new FakeCurrentUser(Guid.NewGuid()),
            new FakeCorrelationIdProvider(),
            idempotency,
            new FakeSessionFactory(),
            audit);
    }

    private static FakeCustomerQuery ActiveCustomer(Guid customerId, decimal limit) =>
        new(customerId, limit, "Active");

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

    private sealed class FakeCustomerQuery(Guid id, decimal limit, string status) : ICustomerQuery
    {
        public Task<CustomerCreditDto?> GetCustomerCreditAsync(Guid customerId, CancellationToken cancellationToken = default) =>
            Task.FromResult<CustomerCreditDto?>(customerId == id ? new CustomerCreditDto(id, limit, status) : null);
    }

    private sealed class FakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            if (_rows.TryGetValue(key, out var existing))
            {
                if (existing.Hash != payloadHash)
                    return Task.FromResult(new IdempotencyClaimResult(IdempotencyClaimStatus.PayloadMismatch));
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
    public async Task MOD_12_Reserve_WithinLimit_Succeeds_AndIncrementsExposure()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var audit = new FakeAuditWriter();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), audit);

        var result = await service.ReserveAsync(customerId, Guid.NewGuid(), 200m, Guid.NewGuid(), "k1");

        Assert.True(result.Succeeded);
        Assert.Equal(200m, result.ReservedAmount);
        Assert.Equal(200m, result.NewExposure);
        var exposure = await db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(200m, exposure.OpenOrderExposure);
        Assert.Equal(1, exposure.Version);
        Assert.Contains("CreditReserved", audit.Actions);
    }

    [Fact]
    public async Task MOD_12_Reserve_OverLimit_FailsClosed_OverLimit()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 100m), new FakeIdempotencyStore(), new FakeAuditWriter());

        var result = await service.ReserveAsync(customerId, Guid.NewGuid(), 200m, Guid.NewGuid(), "k1");

        Assert.False(result.Succeeded);
        Assert.Equal("OverLimit", result.RejectionReason);
        Assert.Empty(await db.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task MOD_12_Reserve_BlockedCustomer_FailsClosed_Blocked()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, new FakeCustomerQuery(customerId, 1000m, "Blocked"), new FakeIdempotencyStore(), new FakeAuditWriter());

        var result = await service.ReserveAsync(customerId, Guid.NewGuid(), 10m, Guid.NewGuid(), "k1");

        Assert.False(result.Succeeded);
        Assert.Equal("Blocked", result.RejectionReason);
    }

    [Fact]
    public async Task MOD_12_Reserve_IdempotentReplay_NoDoubleReservation()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), new FakeAuditWriter());

        var first = await service.ReserveAsync(customerId, soId, 200m, Guid.NewGuid(), "k1");
        var second = await service.ReserveAsync(customerId, soId, 200m, Guid.NewGuid(), "k1");

        Assert.True(first.Succeeded);
        Assert.True(second.Succeeded);
        var exposure = await db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(200m, exposure.OpenOrderExposure); // not 400
        Assert.Single(await db.CreditReservations.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task MOD_12_Reserve_PayloadMismatch_Rejected()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), new FakeAuditWriter());

        await service.ReserveAsync(customerId, soId, 200m, Guid.NewGuid(), "k1");

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            service.ReserveAsync(customerId, soId, 300m, Guid.NewGuid(), "k1"));
    }

    [Fact]
    public async Task MOD_14_Release_ReducesExposure_AndReservation()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var audit = new FakeAuditWriter();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), audit);

        await service.ReserveAsync(customerId, soId, 200m, Guid.NewGuid(), "r1");
        var release = await service.ReleaseAsync(customerId, soId, 100m, Guid.NewGuid(), "rel1");

        Assert.True(release.Succeeded);
        Assert.Equal(100m, release.ReleasedAmount);
        Assert.Equal(100m, release.NewExposure);
        var exposure = await db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(100m, exposure.OpenOrderExposure);
        Assert.Contains("CreditReleased", audit.Actions);
    }

    [Fact]
    public async Task MOD_14_Release_NeverBelowZero()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), new FakeAuditWriter());

        await service.ReserveAsync(customerId, soId, 200m, Guid.NewGuid(), "r1");
        var release = await service.ReleaseAsync(customerId, soId, 500m, Guid.NewGuid(), "rel1");

        Assert.True(release.Succeeded);
        Assert.Equal(200m, release.ReleasedAmount); // capped at reserved
        var exposure = await db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(0m, exposure.OpenOrderExposure);
    }

    [Fact]
    public async Task MOD_11_GetExposure_NoRow_ReturnsLimitFromMaster()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 500m), new FakeIdempotencyStore(), new FakeAuditWriter());

        var dto = await service.GetExposureAsync(customerId);

        Assert.Equal(500m, dto.CreditLimit);
        Assert.Equal(500m, dto.RemainingCredit);
        Assert.Equal(0m, dto.OutstandingInvoices);
        Assert.False(dto.IsBlocked);
    }

    [Fact]
    public async Task MOD_11_GetExposure_WithReservation_ReflectsRemaining()
    {
        using var db = NewContext();
        var customerId = Guid.NewGuid();
        var service = BuildService(db, ActiveCustomer(customerId, 1000m), new FakeIdempotencyStore(), new FakeAuditWriter());

        await service.ReserveAsync(customerId, Guid.NewGuid(), 300m, Guid.NewGuid(), "r1");
        var dto = await service.GetExposureAsync(customerId);

        Assert.Equal(300m, dto.OpenOrderExposure);
        Assert.Equal(700m, dto.RemainingCredit);
        Assert.Equal("1", dto.Version);
    }
}