using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.MasterData.Contracts.Customer;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// MOD-11…15 / FIN-041 integration tests on a throwaway SQL Server database.
/// The shared development database is never modified. Requirement IDs are
/// included in every test name (NFR-051).
/// </summary>
public sealed class CreditExposureIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;

    public CreditExposureIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("FinCredit");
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
            await _db.DisposeAsync();
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    private static CreditExposureService BuildService(
        FinanceDbContext db, FakeCustomerQuery customerQuery, FakeIdempotencyStore idempotency, FakeAuditWriter audit) =>
        new(db, customerQuery, new FakeCurrentUser(Guid.NewGuid()), new FakeCorrelationIdProvider(),
            idempotency, new FakeSessionFactory(), audit);

    [Fact]
    public async Task MOD_12_Integration_Reserve_PersistsExposureAndReservation()
    {
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var service = BuildService(_db, new FakeCustomerQuery(customerId, 1000m, "Active"), new FakeIdempotencyStore(), new FakeAuditWriter());

        var result = await service.ReserveAsync(customerId, soId, 250m, Guid.NewGuid(), "k1");

        Assert.True(result.Succeeded);
        var exposure = await _db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(250m, exposure.OpenOrderExposure);
        Assert.Equal(1, exposure.Version);
        var reservation = await _db.CreditReservations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(250m, reservation.ReservedAmount);
        Assert.Equal(soId, reservation.SalesOrderId);
    }

    [Fact]
    public async Task MOD_12_Integration_DuplicateDelivery_NoDoubleReservation()
    {
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var idempotency = new FakeIdempotencyStore();
        var service = BuildService(_db, new FakeCustomerQuery(customerId, 1000m, "Active"), idempotency, new FakeAuditWriter());

        await service.ReserveAsync(customerId, soId, 250m, Guid.NewGuid(), "k1");
        await service.ReserveAsync(customerId, soId, 250m, Guid.NewGuid(), "k1");

        var exposure = await _db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(250m, exposure.OpenOrderExposure);
        Assert.Single(await _db.CreditReservations.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task MOD_12_Integration_OverLimit_NoExposureRowWritten()
    {
        var customerId = Guid.NewGuid();
        var service = BuildService(_db, new FakeCustomerQuery(customerId, 100m, "Active"), new FakeIdempotencyStore(), new FakeAuditWriter());

        var result = await service.ReserveAsync(customerId, Guid.NewGuid(), 500m, Guid.NewGuid(), "k1");

        Assert.False(result.Succeeded);
        Assert.Equal("OverLimit", result.RejectionReason);
        Assert.Empty(await _db.CustomerCreditExposures.IgnoreQueryFilters().ToListAsync());
    }

    [Fact]
    public async Task MOD_14_Integration_Release_PersistsReducedExposure()
    {
        var customerId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var service = BuildService(_db, new FakeCustomerQuery(customerId, 1000m, "Active"), new FakeIdempotencyStore(), new FakeAuditWriter());

        await service.ReserveAsync(customerId, soId, 400m, Guid.NewGuid(), "r1");
        var release = await service.ReleaseAsync(customerId, soId, 150m, Guid.NewGuid(), "rel1");

        Assert.True(release.Succeeded);
        var exposure = await _db.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(250m, exposure.OpenOrderExposure);
        var reservation = await _db.CreditReservations.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(250m, reservation.ReservedAmount);
        Assert.Equal(150m, reservation.ReleasedAmount);
    }

    [Fact]
    public async Task MOD_12_Integration_UniqueConstraint_BlocksDuplicateCustomerExposure()
    {
        var customerId = Guid.NewGuid();
        _db.CustomerCreditExposures.Add(new CustomerCreditExposure
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            Version = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        _db.CustomerCreditExposures.Add(new CustomerCreditExposure
        {
            Id = Guid.NewGuid(),
            CustomerId = customerId,
            Version = 0,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }

    [Fact]
    public async Task MOD_12_Integration_ConcurrentReserve_Serialized_NoOverReserve()
    {
        // Two concurrent reserves on a 1000 limit, each 600 → exactly one succeeds,
        // one is rejected OverLimit; exposure never exceeds the limit. Uses two
        // independent DbContext instances (a DbContext is not thread-safe) so the
        // serialization is exercised at the real SQL Server level (unique index +
        // Version concurrency token), not in EF's change tracker.
        var customerId = Guid.NewGuid();
        var customerQuery = new FakeCustomerQuery(customerId, 1000m, "Active");

        var options = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;

        await using var dbA = new FinanceDbContext(options, SystemBranchScope.Create());
        await using var dbB = new FinanceDbContext(options, SystemBranchScope.Create());
        var svcA = BuildService(dbA, customerQuery, new FakeIdempotencyStore(), new FakeAuditWriter());
        var svcB = BuildService(dbB, customerQuery, new FakeIdempotencyStore(), new FakeAuditWriter());

        var t1 = svcA.ReserveAsync(customerId, Guid.NewGuid(), 600m, Guid.NewGuid(), "c1");
        var t2 = svcB.ReserveAsync(customerId, Guid.NewGuid(), 600m, Guid.NewGuid(), "c2");
        var outcomes = await Task.WhenAll(
            t1.ContinueWith(t => t.Exception is null ? t.Result.Succeeded : false),
            t2.ContinueWith(t => t.Exception is null ? t.Result.Succeeded : false));

        await using var verify = new FinanceDbContext(options, SystemBranchScope.Create());
        var exposure = await verify.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.True(exposure.OpenOrderExposure <= 1000m);
        // Exactly one reservation wins; the loser is rejected or fails on the
        // unique constraint / concurrency token — never a silent over-reserve.
        Assert.Equal(1, outcomes.Count(succeeded => succeeded));
    }

    [Fact]
    public async Task MOD_12_Integration_ConcurrentFirstReserve_UniqueViolation_RetriesAsInsertOrGet()
    {
        // PART 0 (FULFILL-1): deterministic proof that the 2627/2601 retry in
        // ReserveAsync is idempotent insert-or-get, not blind. Context B reads
        // "no exposure row", stages its inserts, then a SaveChanges gate holds
        // it BEFORE any SQL runs; context A then creates and commits the row
        // for real. When the gate opens, B's INSERT must hit the unique index
        // (2627) and the retry must re-read A's row and apply B's amount on
        // top — exactly one exposure row, exposure = A + B, no swallowed error.
        var customerId = Guid.NewGuid();
        var customerQuery = new FakeCustomerQuery(customerId, 1000m, "Active");
        var soA = Guid.NewGuid();
        var soB = Guid.NewGuid();

        var gate = new GateFirstSaveInterceptor();
        var optionsA = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .Options;
        var optionsB = new DbContextOptionsBuilder<FinanceDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", FinanceDbContext.Schema))
            .AddInterceptors(gate)
            .Options;

        await using var dbA = new FinanceDbContext(optionsA, SystemBranchScope.Create());
        await using var dbB = new FinanceDbContext(optionsB, SystemBranchScope.Create());
        var svcA = BuildService(dbA, customerQuery, new FakeIdempotencyStore(), new FakeAuditWriter());
        var svcB = BuildService(dbB, customerQuery, new FakeIdempotencyStore(), new FakeAuditWriter());

        var taskB = svcB.ReserveAsync(customerId, soB, 250m, Guid.NewGuid(), "gate-b");
        await gate.AtSave.WaitAsync(TimeSpan.FromMinutes(2));

        var resultA = await svcA.ReserveAsync(customerId, soA, 250m, Guid.NewGuid(), "gate-a");
        Assert.True(resultA.Succeeded);

        gate.Open();
        var resultB = await taskB.WaitAsync(TimeSpan.FromMinutes(2));

        Assert.True(resultB.Succeeded);
        Assert.Equal(2, gate.SaveAttempts); // first INSERT (2627) + retry INSERT-or-UPDATE

        await using var verify = new FinanceDbContext(optionsA, SystemBranchScope.Create());
        var exposure = await verify.CustomerCreditExposures.IgnoreQueryFilters().SingleAsync();
        Assert.Equal(500m, exposure.OpenOrderExposure);
        Assert.Equal(2, exposure.Version);
        var reservations = await verify.CreditReservations.IgnoreQueryFilters().ToListAsync();
        Assert.Equal(2, reservations.Count);
        Assert.All(reservations, r => Assert.Equal(250m, r.ReservedAmount));
    }

    #region Fakes

    /// <summary>Gates the FIRST SaveChanges on TCS signals (no sleeps); later saves pass through.</summary>
    private sealed class GateFirstSaveInterceptor : SaveChangesInterceptor
    {
        private readonly TaskCompletionSource _atSave = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _open = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _saves;

        public Task AtSave => _atSave.Task;

        public int SaveAttempts => _saves;

        public void Open() => _open.TrySetResult();

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (Interlocked.Increment(ref _saves) == 1)
            {
                _atSave.TrySetResult();
                await _open.Task.WaitAsync(cancellationToken);
            }

            return await base.SavingChangesAsync(eventData, result, cancellationToken);
        }
    }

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
        private readonly object _gate = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(string key, string payloadHash, CancellationToken cancellationToken = default)
        {
            lock (_gate)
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
        }

        public Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _rows[key] = (_rows[key].Hash, "Completed");
            }
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                _rows.Remove(key);
            }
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