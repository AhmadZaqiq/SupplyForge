using System.Data;
using System.Data.Common;
using System.Text.Json;
using Microsoft.Data.SqlClient;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using SupplyForge.Finance.Domain;
using SupplyForge.Finance.Infrastructure.Data;
using SupplyForge.Finance.Infrastructure.Services;
using SupplyForge.PlatformCore.Contracts.Security;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Security;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Auditing;
using SupplyForge.Shared.Data;
using SupplyForge.Shared.Idempotency;
using SupplyForge.Shared.Notifications;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.Finance.IntegrationTests;

/// <summary>
/// Integration tests for Finance invoice generation (B1: FIN-027…039, FIN-029a).
/// Uses a throwaway SQL Server database per test class — the shared development
/// database is never modified. Requirement IDs are included in every test name
/// (NFR-051).
/// </summary>
public sealed class InvoiceGenerationIntegrationTests : IAsyncLifetime
{
    private readonly string _dbName;
    private FinanceDbContext _db = null!;
    private InvoiceGenerationService _service = null!;

    public InvoiceGenerationIntegrationTests()
    {
        _dbName = ThrowawayDatabase.NewName("Finance");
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
        _db = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await _db.Database.MigrateAsync();

        _service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(Guid.NewGuid()),
            new IntegrationFakeAuditWriter());
    }

    public async Task DisposeAsync()
    {
        if (_db != null)
        {
            await _db.DisposeAsync();
        }
        await ThrowawayDatabase.DropAsync(_dbName);
    }

    [Fact]
    public async Task FIN_027_Integration_CreateFromDispatch_CreatesNotStartedRow()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var id = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.Id == id);
        Assert.Equal(InvoiceGenerationStatus.NotStarted, gen.Status);
        Assert.Equal(branchId, gen.BranchId);
        Assert.Null(gen.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_027_Integration_AllowsAwaitingInvoice_RejectsInvalidStatus()
    {
        var branchId = Guid.NewGuid();

        // AwaitingInvoice is allowed by the widened CHECK constraint.
        var awaiting = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.AwaitingInvoice,
            CustomerInvoiceId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(awaiting);
        await _db.SaveChangesAsync();

        // An invalid status is rejected by the CHECK constraint.
        var invalid = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = (InvoiceGenerationStatus)999,
            CustomerInvoiceId = null,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(invalid);
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_027_ProcessGeneration_NotStartedToAwaitingInvoice()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var genId = await service.CreateFromDispatchAsync(
            Guid.NewGuid(), Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.ProcessGenerationAsync(genId);

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
        Assert.Null(gen.CustomerInvoiceId);
    }

    [Fact]
    public async Task FIN_028_Integration_UniqueDispatchId_Constraint()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var customerId = Guid.NewGuid();
        var id1 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);
        var id2 = await service.CreateFromDispatchAsync(
            dispatchId, soId, branchId, customerId);

        Assert.Equal(id1, id2);

        int count = await _db.InvoiceGenerations.CountAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(1, count);
    }

    [Fact]
    public async Task NFR_011_Integration_ConcurrentCreateFromDispatch_NoDoubleInvoice()
    {
        // NFR-011 / FIN-028: two overlapping CreateFromDispatchAsync calls for the
        // SAME dispatch must never create two InvoiceGeneration rows (no double
        // invoice). Each call runs in its OWN real SQL Server transaction on its OWN
        // DbContext (the no-op session factory does not commit/rollback them), so the
        // two inserts genuinely overlap at the unique DispatchId index (FIN-028).
        //
        // This test proves ACTUAL SQL Server blocking (not just task scheduling):
        //   1. tx1 inserts the row and stays OPEN (uncommitted) — it holds the unique
        //      DispatchId key lock. `await t1` is the gate: t1 only completes after its
        //      SaveChangesAsync has written the row inside tx1.
        //   2. t2 attempts the SAME DispatchId on tx2. A separate MONITOR connection
        //      polls sys.dm_exec_requests until it observes a request whose
        //      blocking_session_id == SPID(tx1) — i.e. t2 is genuinely WAITING on t1's
        //      lock (bounded polling with a clear timeout, never a fixed sleep).
        //   3. Committing tx1 releases the lock; t2's duplicate insert fails with the
        //      unique-index violation (SQL 2601 for a unique index; 2627 for a unique
        //      constraint — both accepted, the actual number is asserted and reported).
        // Exactly one row exists for the dispatch afterwards.
        var branchId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var soId = Guid.NewGuid();
        var customerId = Guid.NewGuid();

        var db1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var db2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var tx1 = await db1.Database.BeginTransactionAsync();
        await using var tx2 = await db2.Database.BeginTransactionAsync();

        try
        {
            var svc1 = new InvoiceGenerationService(
                db1, new IntegrationFakeCurrentUser(Guid.NewGuid()),
                new IntegrationFakePermissionResolver(),
                new IntegrationFakeCorrelationIdProvider(),
                new IntegrationFakeIdempotencyStore(),
                new IntegrationFakeOutbox(),
                new IntegrationFakeSessionFactory(),
                new IntegrationFakeBranchGuard(branchId),
                new IntegrationFakeAuditWriter());

            // Gate: t1 inserts inside tx1 and completes; tx1 stays open holding the key.
            var id1 = await svc1.CreateFromDispatchAsync(dispatchId, soId, branchId, customerId);
            int spid1 = await GetSpidAsync(db1);

            var svc2 = new InvoiceGenerationService(
                db2, new IntegrationFakeCurrentUser(Guid.NewGuid()),
                new IntegrationFakePermissionResolver(),
                new IntegrationFakeCorrelationIdProvider(),
                new IntegrationFakeIdempotencyStore(),
                new IntegrationFakeOutbox(),
                new IntegrationFakeSessionFactory(),
                new IntegrationFakeBranchGuard(branchId),
                new IntegrationFakeAuditWriter());

            // t2 blocks on tx1's uncommitted DispatchId key.
            Task<Guid> t2 = svc2.CreateFromDispatchAsync(dispatchId, soId, branchId, customerId);

            // Prove the block at the SQL Server level via a monitor connection.
            int spid2 = await WaitForBlockingSessionAsync(spid1);

            // Release the lock: t2's duplicate insert now fails.
            await tx1.CommitAsync();

            SqlException? sqlError = await ExpectUniqueViolationAsync(t2);

            // The loser is rejected by the intended DispatchId uniqueness rule.
            Assert.NotNull(sqlError);
            Assert.True(
                sqlError!.Number is 2601 or 2627,
                $"expected unique-index/constraint violation 2601/2627, got {sqlError.Number}: {sqlError.Message}");
            Assert.Contains("DispatchId", sqlError.Message, StringComparison.OrdinalIgnoreCase);

            // Exactly one row exists for the dispatch, with t1's id.
            int count = await _db.InvoiceGenerations.CountAsync(g => g.DispatchId == dispatchId);
            Assert.Equal(1, count);
            Assert.Equal(id1, (await _db.InvoiceGenerations.SingleAsync(g => g.DispatchId == dispatchId)).Id);
        }
        finally
        {
            await tx2.RollbackAsync();
            await db1.DisposeAsync();
            await db2.DisposeAsync();
        }
    }

    [Fact]
    public async Task IDEM_05_ProcessGeneration_ConcurrentSameId_WaitsAndReplays_NoException()
    {
        // IDEM-05 / FIN-027: two concurrent ProcessGenerationAsync calls on the
        // SAME generation id (same user, hence the same per-attempt process
        // key process:{id}:attempt:1, IDEM-02) must execute exactly once; the
        // loser waits and replays — it must NOT surface the old InProgress
        // exception.
        //
        // Deterministic DMV-blocking style (as NFR_011 above), with the REAL
        // PlatformSharedServices idempotency store on PlatformCoreDbContext:
        //   1. svc1 runs to completion inside txF1/txP1 held OPEN by this test
        //      (`await svc1...` is the gate): its claim row (InProgress ->
        //      Completed inside txP1) and its generation writes (txF1) are
        //      uncommitted, holding the claim-key lock on SPID(txP1).
        //   2. svc2 (own contexts/transactions, same user) first reads the
        //      persisted attempt count (FIN-020 INC3 per-attempt key, D6):
        //      that read blocks on svc1's uncommitted attempt insert
        //      (SPID(txF1)), or — if it reads before svc1's insert — its claim
        //      insert blocks on txP1's uncommitted key. A monitor connection
        //      polls sys.dm_exec_requests until it observes
        //      blocking_session_id in (SPID(txF1), SPID(txP1)) with
        //      wait_type LIKE 'LCK%'.
        //   3. Committing txP1/txF1 releases the loser: it either replays the
        //      winner's completed attempt-1 key, or sees the terminal
        //      Succeeded generation and no-ops — no exception, exactly one
        //      attempt row.
        var branchId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        // Real platform tables (idempotency store) in the same throwaway DB.
        await using (var pc = new PlatformCoreDbContext(PlatformCoreOptions()))
        {
            await pc.Database.MigrateAsync();
        }

        var genId = Guid.NewGuid();
        _db.InvoiceGenerations.Add(new InvoiceGeneration
        {
            Id = genId,
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.NotStarted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        var dbF1 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var dbP1 = new PlatformCoreDbContext(PlatformCoreOptions());
        var dbF2 = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var dbP2 = new PlatformCoreDbContext(PlatformCoreOptions());
        await using var txF1 = await dbF1.Database.BeginTransactionAsync();
        await using var txP1 = await dbP1.Database.BeginTransactionAsync();
        await using var txF2 = await dbF2.Database.BeginTransactionAsync();
        await using var txP2 = await dbP2.Database.BeginTransactionAsync();

        try
        {
            var svc1 = new InvoiceGenerationService(
                dbF1, new IntegrationFakeCurrentUser(userId),
                new IntegrationFakePermissionResolver(),
                new IntegrationFakeCorrelationIdProvider(),
                new PlatformSharedServices(dbP1, TimeProvider.System),
                new IntegrationFakeOutbox(),
                new IntegrationFakeSessionFactory(),
                new IntegrationFakeBranchGuard(branchId),
                new IntegrationFakeAuditWriter());

            // Gate: svc1 completes inside the still-open txF1/txP1.
            await svc1.ProcessGenerationAsync(genId);
            int spid1 = await GetSpidAsync(dbP1);
            int spidF1 = await GetSpidAsync(dbF1);

            var svc2 = new InvoiceGenerationService(
                dbF2, new IntegrationFakeCurrentUser(userId),
                new IntegrationFakePermissionResolver(),
                new IntegrationFakeCorrelationIdProvider(),
                new PlatformSharedServices(dbP2, TimeProvider.System),
                new IntegrationFakeOutbox(),
                new IntegrationFakeSessionFactory(),
                new IntegrationFakeBranchGuard(branchId),
                new IntegrationFakeAuditWriter());

            // svc2 blocks (attempt-count read on txF1, or claim insert on txP1).
            Task t2 = svc2.ProcessGenerationAsync(genId);

            // Prove the block at SQL Server level via a monitor connection.
            int blockedSpid = await WaitForBlockingSessionAsync(spid1, spidF1);
            Assert.True(blockedSpid != spid1 && blockedSpid != spidF1,
                $"waiter SPID {blockedSpid} must differ from blocker SPIDs txP1 {spid1} / txF1 {spidF1}");

            await txP1.CommitAsync();
            await txF1.CommitAsync();

            // IDEM-05: wait-and-replay — completes without an InProgress exception.
            Exception? t2Error = null;
            try
            {
                await t2;
            }
            catch (Exception ex)
            {
                t2Error = ex;
            }

            Assert.True(t2Error is null, $"svc2 Process failed: {t2Error}");

            await using var checkDb = new FinanceDbContext(
                ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
            var gen = await checkDb.InvoiceGenerations
                .AsNoTracking()
                .SingleAsync(g => g.Id == genId);
            Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
            Assert.Null(gen.CustomerInvoiceId);
            Assert.Equal(1, await checkDb.InvoiceGenerationAttempts
                .CountAsync(a => a.InvoiceGenerationId == genId));
        }
        finally
        {
            await txF2.RollbackAsync();
            await txP2.RollbackAsync();
            await dbF1.DisposeAsync();
            await dbP1.DisposeAsync();
            await dbF2.DisposeAsync();
            await dbP2.DisposeAsync();
        }
    }

    [Fact]
    public async Task IDEM_06_ProcessGeneration_Claim_HasAtLeast7DayExpiry()
    {
        // IDEM-06/07: the process:{id} claim made by ProcessGenerationAsync is
        // a dispatch-derived key, so the real store must persist
        // ExpiresAt = claimTime + DispatchToInvoiceRetention (7 days) — not
        // the 72-hour TryClaimAsync default used by the plain replay path
        // (the B1-CLOSEOUT regression this guards).
        var branchId = Guid.NewGuid();
        var userId = Guid.NewGuid();

        await using (var pc = new PlatformCoreDbContext(PlatformCoreOptions()))
        {
            await pc.Database.MigrateAsync();
        }

        var genId = Guid.NewGuid();
        _db.InvoiceGenerations.Add(new InvoiceGeneration
        {
            Id = genId,
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.NotStarted,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        await using var dbF = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var dbP = new PlatformCoreDbContext(PlatformCoreOptions());
        var svc = new InvoiceGenerationService(
            dbF, new IntegrationFakeCurrentUser(userId),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new PlatformSharedServices(dbP, TimeProvider.System),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var before = DateTimeOffset.UtcNow;
        await svc.ProcessGenerationAsync(genId);
        var after = DateTimeOffset.UtcNow;

        string key = $"invoice-generation:{userId}:process:{genId}:attempt:1";
        var expiresAt = await ReadIdempotencyExpiresAt(key);
        Assert.NotNull(expiresAt);
        Assert.True(expiresAt!.Value >= before.AddDays(7).AddMinutes(-1),
            $"process claim must retain >= 7d (IDEM-06/07); ExpiresAt={expiresAt.Value:o}, before={before:o}");
        Assert.True(expiresAt.Value <= after.AddDays(7).AddMinutes(1),
            $"process claim expiry overshot the 7d retention; ExpiresAt={expiresAt.Value:o}, after={after:o}");

        await using var checkDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var gen = await checkDb.InvoiceGenerations
            .AsNoTracking()
            .SingleAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
    }

    [Fact]
    public async Task IDEM_06_RetryGeneration_Claim_HasAtLeast7DayExpiry()
    {
        // IDEM-06/07: the retry:{dispatchId} claim made by
        // RetryGenerationAsync (and the process:{id} claim its inner
        // ProcessGenerationAsync makes) must both persist a >= 7-day
        // ExpiresAt in the real store.
        var branchId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        var dispatchId = Guid.NewGuid();
        var genId = Guid.NewGuid();

        await using (var pc = new PlatformCoreDbContext(PlatformCoreOptions()))
        {
            await pc.Database.MigrateAsync();
        }

        _db.InvoiceGenerations.Add(new InvoiceGeneration
        {
            Id = genId,
            DispatchId = dispatchId,
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        await using var dbF = new FinanceDbContext(ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        await using var dbP = new PlatformCoreDbContext(PlatformCoreOptions());
        var svc = new InvoiceGenerationService(
            dbF, new IntegrationFakeCurrentUser(userId),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new PlatformSharedServices(dbP, TimeProvider.System),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var before = DateTimeOffset.UtcNow;
        await svc.RetryGenerationAsync(dispatchId);
        var after = DateTimeOffset.UtcNow;

        foreach (string key in new[]
        {
            $"invoice-generation:{userId}:retry:{dispatchId}",
            $"invoice-generation:{userId}:process:{genId}:attempt:1",
        })
        {
            var expiresAt = await ReadIdempotencyExpiresAt(key);
            Assert.NotNull(expiresAt);
            Assert.True(expiresAt!.Value >= before.AddDays(7).AddMinutes(-1),
                $"claim '{key}' must retain >= 7d (IDEM-06/07); ExpiresAt={expiresAt.Value:o}, before={before:o}");
            Assert.True(expiresAt.Value <= after.AddDays(7).AddMinutes(1),
                $"claim '{key}' expiry overshot the 7d retention; ExpiresAt={expiresAt.Value:o}, after={after:o}");
        }

        await using var checkDb = new FinanceDbContext(
            ThrowawayDatabase.Finance(_dbName), SystemBranchScope.Create());
        var gen = await checkDb.InvoiceGenerations
            .AsNoTracking()
            .SingleAsync(g => g.Id == genId);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice, gen.Status);
    }

    private async Task<DateTimeOffset?> ReadIdempotencyExpiresAt(string key)
    {
        await using var pc = new PlatformCoreDbContext(PlatformCoreOptions());
        return await pc.IdempotencyKeys
            .AsNoTracking()
            .Where(x => x.Key == key)
            .Select(x => x.ExpiresAt)
            .SingleOrDefaultAsync();
    }

    private DbContextOptions<PlatformCoreDbContext> PlatformCoreOptions() =>
        new DbContextOptionsBuilder<PlatformCoreDbContext>()
            .UseSqlServer(ThrowawayDatabase.For(_dbName), sql =>
                sql.MigrationsHistoryTable("__EFMigrationsHistory", PlatformCoreDbContext.Schema))
            .Options;

    private static async Task<int> GetSpidAsync(DbContext db)
    {
        DbConnection connection = db.Database.GetDbConnection();
        if (connection.State != System.Data.ConnectionState.Open)
        {
            await connection.OpenAsync();
        }

        await using DbCommand command = connection.CreateCommand();
        command.CommandText = "SELECT @@SPID";
        IDbContextTransaction? current = db.Database.CurrentTransaction;
        if (current is not null)
        {
            command.Transaction = (DbTransaction)current.GetDbTransaction();
        }

        return Convert.ToInt32(await command.ExecuteScalarAsync(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private async Task<int> WaitForBlockingSessionAsync(int blockingSpid, int? alsoBlockingSpid = null)
    {
        // Bounded polling (NOT a fixed sleep): the synchronisation signal is the
        // observed DMV state, the delay only bounds how often we look. 15s timeout.
        const int timeoutMs = 15_000;
        const int pollMs = 25;
        string connectionString = ThrowawayDatabase.For(_dbName);
        int waited = 0;
        while (waited < timeoutMs)
        {
            await using SqlConnection monitor = new(connectionString);
            await monitor.OpenAsync();
            await using SqlCommand command = monitor.CreateCommand();
            command.CommandText =
                "SELECT TOP 1 session_id FROM sys.dm_exec_requests " +
                "WHERE blocking_session_id IN (@blockingSpid, @alsoBlockingSpid) AND wait_type LIKE 'LCK%'";
            command.Parameters.AddWithValue("@blockingSpid", blockingSpid);
            command.Parameters.AddWithValue("@alsoBlockingSpid", alsoBlockingSpid ?? -1);
            object? result = await command.ExecuteScalarAsync();
            if (result is not null)
            {
                return Convert.ToInt32(result, System.Globalization.CultureInfo.InvariantCulture);
            }

            await Task.Delay(pollMs);
            waited += pollMs;
        }

        throw new InvalidOperationException(
            $"NFR-011: no request was observed blocked by SPID {blockingSpid} within {timeoutMs}ms " +
            "(sys.dm_exec_requests). The second insert did not reach SQL Server or is not lock-blocked.");
    }

    private static async Task<SqlException?> ExpectUniqueViolationAsync(Task<Guid> task)
    {
        try
        {
            await task;
            return null;
        }
        catch (DbUpdateException ex) when (ex.InnerException is SqlException sql)
        {
            return sql;
        }
    }

    [Fact]
    public async Task FIN_029a_Integration_SkipGeneration_SetsSkippedWithReason()
    {
        var branchId = Guid.NewGuid();
        var service = new InvoiceGenerationService(
            _db,
            new IntegrationFakeCurrentUser(Guid.NewGuid()),
            new IntegrationFakePermissionResolver(),
            new IntegrationFakeCorrelationIdProvider(),
            new IntegrationFakeIdempotencyStore(),
            new IntegrationFakeOutbox(),
            new IntegrationFakeSessionFactory(),
            new IntegrationFakeBranchGuard(branchId),
            new IntegrationFakeAuditWriter());

        var dispatchId = Guid.NewGuid();
        await service.CreateFromDispatchAsync(
            dispatchId, Guid.NewGuid(), branchId, Guid.NewGuid());

        await service.SkipGenerationAsync(
            dispatchId, "non_billable", "Customer is tax-exempt per contract");

        var gen = await _db.InvoiceGenerations.FirstAsync(g => g.DispatchId == dispatchId);
        Assert.Equal(InvoiceGenerationStatus.Skipped, gen.Status);
        Assert.Equal("non_billable", gen.SkipReason);
        Assert.Equal("Customer is tax-exempt per contract", gen.SkipComment);
    }

    #region FIN-037: Monitoring queue

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ReturnsPendingOlderThanThreshold()
    {
        var branchId = Guid.NewGuid();
        var oldPending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
            RowVersion = new byte[8],
        };
        var recentPending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.AddRange(oldPending, recentPending);
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Pending.ToString(), result[0].Status);
        Assert.Equal(oldPending.DispatchId, result[0].DispatchId);
    }

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ReturnsSkippedAnyAge()
    {
        var branchId = Guid.NewGuid();
        var recentSkipped = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Skipped,
            SkipReason = "non_billable",
            SkipComment = "Tax-exempt customer",
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddMinutes(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(recentSkipped);
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.Skipped.ToString(), result[0].Status);
        Assert.Equal("non_billable", result[0].SkipReason);
    }

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_ExcludesSucceededAndNotStarted()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Succeeded,
                // FIN-020 INC1: CK_InvoiceGeneration_Succeeded_HasInvoice
                // requires the link; the state under test is "valid Succeeded
                // is excluded from the monitoring queue".
                CustomerInvoiceId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.NotStarted,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Empty(result);
    }

    [Fact]
    public async Task FIN_037_Integration_GetMonitoringQueue_IncludesAwaitingInvoice()
    {
        var branchId = Guid.NewGuid();
        var awaiting = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.AwaitingInvoice,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-25),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(awaiting);
        await _db.SaveChangesAsync();

        var service = new InvoiceGenerationQueryService(_db);
        var result = await service.GetMonitoringQueueAsync(
            DateTimeOffset.UtcNow.AddHours(-23));

        Assert.Single(result);
        Assert.Equal(InvoiceGenerationStatus.AwaitingInvoice.ToString(), result[0].Status);
        Assert.Equal(awaiting.DispatchId, result[0].DispatchId);
        Assert.Null(result[0].CustomerInvoiceId);
    }

    #endregion

    #region FIN-039: Reconciliation query

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ReturnsPendingAsMismatch()
    {
        var branchId = Guid.NewGuid();
        var pending = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Pending,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(pending);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Pending", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(pending.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ReturnsFailedAsMismatch()
    {
        var branchId = Guid.NewGuid();
        var failed = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Failed,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(failed);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Equal(1, report.FailedCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("Failed", report.Mismatches[0].Status);
        Assert.Equal("High", report.Mismatches[0].Severity);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_ExcludesSucceededAndSkippedWithReason()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Succeeded,
                CustomerInvoiceId = Guid.NewGuid(),
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = Guid.NewGuid(),
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Skipped,
                SkipReason = "non_billable",
                SkipComment = "Tax-exempt customer",
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(2, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    // FIN-020 INC1: CK_InvoiceGeneration_Succeeded_HasInvoice makes
    // Succeeded-without-CustomerInvoice unpersistable in SQL Server, so the
    // false-success mismatch can no longer be seeded here. That branch is
    // still covered at unit level (InvoiceReconciliationQueryTests.
    // FIN_039_Reconcile_FlagsSucceededWithoutCustomerInvoice, InMemory).
    // This integration test asserts the valid state is not a mismatch.
    [Fact]
    public async Task FIN_039_Integration_Reconcile_SucceededWithCustomerInvoice_IsNotMismatch()
    {
        var branchId = Guid.NewGuid();
        var succeeded = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Succeeded,
            CustomerInvoiceId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(succeeded);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_AwaitingInvoiceWithoutSnapshot_IsMismatchMissingDispatchSnapshot()
    {
        var branchId = Guid.NewGuid();
        var awaiting = new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.AwaitingInvoice,
            CustomerInvoiceId = null,
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
            RowVersion = new byte[8],
        };
        _db.InvoiceGenerations.Add(awaiting);
        await _db.SaveChangesAsync();

        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(1, report.MismatchCount);
        Assert.Single(report.Mismatches);
        Assert.Equal("AwaitingInvoice", report.Mismatches[0].Status);
        Assert.Equal("missing_dispatch_snapshot", report.Mismatches[0].SkipReason);
        Assert.Equal("High", report.Mismatches[0].Severity);
        Assert.Equal(awaiting.DispatchId, report.Mismatches[0].DispatchId);
    }

    [Fact]
    public async Task FIN_039_Integration_Reconcile_EmptyWhenNoMatches()
    {
        var service = new InvoiceReconciliationQueryService(_db);
        var report = await service.ReconcileAsync(
            DateTimeOffset.UtcNow.AddHours(-24),
            DateTimeOffset.UtcNow.AddHours(1));

        Assert.Equal(0, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(report.Mismatches);
    }

    #endregion

    #region FIN-039: Reconciliation job service

    [Fact]
    public async Task FIN_039_Job_Integration_RunAsync_CreatesReportRow_WhenNoMismatches()
    {
        var branchId = Guid.NewGuid();
        _db.InvoiceGenerations.Add(new InvoiceGeneration
        {
            Id = Guid.NewGuid(),
            DispatchId = Guid.NewGuid(),
            SalesOrderId = Guid.NewGuid(),
            BranchId = branchId,
            CustomerId = Guid.NewGuid(),
            Status = InvoiceGenerationStatus.Succeeded,
            CustomerInvoiceId = Guid.NewGuid(),
            CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
            UpdatedAt = DateTimeOffset.UtcNow.AddHours(-1),
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        var service = new ReconciliationJobService(_db, new InvoiceReconciliationQueryService(_db));
        int mismatchCount = await service.RunAsync();

        Assert.Equal(0, mismatchCount);
        var report = await _db.ReconciliationReports.SingleAsync();
        Assert.Equal(1, report.TotalChecked);
        Assert.Equal(0, report.MismatchCount);
        Assert.Empty(await _db.ReconciliationMismatches.ToListAsync());
    }

    [Fact]
    public async Task FIN_039_Job_Integration_RunAsync_CreatesReportAndMismatchRows()
    {
        var branchId = Guid.NewGuid();
        var pendingDispatch = Guid.NewGuid();
        var failedDispatch = Guid.NewGuid();
        _db.InvoiceGenerations.AddRange(
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = pendingDispatch,
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Pending,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-5),
                RowVersion = new byte[8],
            },
            new InvoiceGeneration
            {
                Id = Guid.NewGuid(),
                DispatchId = failedDispatch,
                SalesOrderId = Guid.NewGuid(),
                BranchId = branchId,
                CustomerId = Guid.NewGuid(),
                Status = InvoiceGenerationStatus.Failed,
                CreatedAt = DateTimeOffset.UtcNow.AddDays(-2),
                UpdatedAt = DateTimeOffset.UtcNow.AddHours(-3),
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        var service = new ReconciliationJobService(_db, new InvoiceReconciliationQueryService(_db));
        int mismatchCount = await service.RunAsync();

        Assert.Equal(2, mismatchCount);
        var report = await _db.ReconciliationReports.SingleAsync();
        Assert.Equal(2, report.TotalChecked);
        Assert.Equal(2, report.MismatchCount);
        Assert.Equal(1, report.PendingCount);
        Assert.Equal(1, report.FailedCount);

        var mismatches = await _db.ReconciliationMismatches
            .OrderBy(m => m.Status)
            .ToListAsync();
        Assert.Equal(2, mismatches.Count);
        Assert.Equal("Failed", mismatches[0].Status);
        Assert.Equal("Pending", mismatches[1].Status);
        Assert.All(mismatches, m => Assert.Equal(report.Id, m.ReportId));
        Assert.All(mismatches, m => Assert.Equal(branchId, m.BranchId));
    }

    #endregion

    #region FIN-001/002: Supplier invoice (B2)

    [Fact]
    public async Task FIN_001_Integration_SupplierInvoice_CanCreateAndSave()
    {
        var branchId = Guid.NewGuid();
        var invoice = new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-INV-001",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 10.00m,
            TotalAmount = 100.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        };
        _db.SupplierInvoices.Add(invoice);
        await _db.SaveChangesAsync();

        var saved = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(invoice.Id, saved.Id);
        Assert.Equal(invoice.SupplierId, saved.SupplierId);
        Assert.Equal(invoice.InvoiceNumber, saved.InvoiceNumber);
        Assert.Equal(SupplierInvoiceStatus.Draft, saved.Status);
    }

    [Fact]
    public async Task FIN_001_Integration_SupplierInvoice_CanTransitionThroughStatuses()
    {
        var branchId = Guid.NewGuid();
        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = Guid.NewGuid(),
            InvoiceNumber = "SUP-INV-002",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = branchId,
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        var invoice = await _db.SupplierInvoices.SingleAsync();
        invoice.Status = SupplierInvoiceStatus.Matched;
        await _db.SaveChangesAsync();

        var updated = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Matched, updated.Status);

        updated.Status = SupplierInvoiceStatus.Approved;
        await _db.SaveChangesAsync();

        var approved = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Approved, approved.Status);

        approved.Status = SupplierInvoiceStatus.Paid;
        await _db.SaveChangesAsync();

        var paid = await _db.SupplierInvoices.SingleAsync();
        Assert.Equal(SupplierInvoiceStatus.Paid, paid.Status);
    }

    [Fact]
    public async Task FIN_002_Integration_SupplierInvoice_UniquePerSupplier_RejectsDuplicate()
    {
        var supplierId = Guid.NewGuid();
        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            InvoiceNumber = "SUP-DUP",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = Guid.NewGuid(),
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await _db.SaveChangesAsync();

        _db.SupplierInvoices.Add(new SupplierInvoice
        {
            Id = Guid.NewGuid(),
            SupplierId = supplierId,
            InvoiceNumber = "SUP-DUP",
            InvoiceDate = DateTimeOffset.UtcNow,
            DueDate = DateTimeOffset.UtcNow.AddDays(30),
            TaxAmount = 5.00m,
            TotalAmount = 50.00m,
            BranchId = Guid.NewGuid(),
            Status = SupplierInvoiceStatus.Draft,
            CreatedAt = DateTimeOffset.UtcNow,
            UpdatedAt = DateTimeOffset.UtcNow,
            RowVersion = new byte[8],
        });
        await Assert.ThrowsAsync<DbUpdateException>(() => _db.SaveChangesAsync());
    }

    [Fact]
    public async Task FIN_002_Integration_SupplierInvoice_AllowsSameNumberDifferentSupplier()
    {
        _db.SupplierInvoices.AddRange(
            new SupplierInvoice
            {
                Id = Guid.NewGuid(),
                SupplierId = Guid.NewGuid(),
                InvoiceNumber = "SUP-SAME",
                InvoiceDate = DateTimeOffset.UtcNow,
                DueDate = DateTimeOffset.UtcNow.AddDays(30),
                TaxAmount = 5.00m,
                TotalAmount = 50.00m,
                BranchId = Guid.NewGuid(),
                Status = SupplierInvoiceStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            },
            new SupplierInvoice
            {
                Id = Guid.NewGuid(),
                SupplierId = Guid.NewGuid(),
                InvoiceNumber = "SUP-SAME",
                InvoiceDate = DateTimeOffset.UtcNow,
                DueDate = DateTimeOffset.UtcNow.AddDays(30),
                TaxAmount = 5.00m,
                TotalAmount = 50.00m,
                BranchId = Guid.NewGuid(),
                Status = SupplierInvoiceStatus.Draft,
                CreatedAt = DateTimeOffset.UtcNow,
                UpdatedAt = DateTimeOffset.UtcNow,
                RowVersion = new byte[8],
            });
        await _db.SaveChangesAsync();

        Assert.Equal(2, await _db.SupplierInvoices.CountAsync(i => i.InvoiceNumber == "SUP-SAME"));
    }

    #endregion

    #region Fakes

    private sealed class IntegrationFakeCurrentUser(Guid userId) : ICurrentUser
    {
        public Guid? UserId => userId;
        public bool IsAuthenticated => true;
    }

    private sealed class IntegrationFakeCorrelationIdProvider : ICorrelationIdProvider
    {
        public string? GetCorrelationId() => null;
    }

    private sealed class IntegrationFakeBranchGuard(Guid accessibleBranchId) : IBranchGuard
    {
        public bool CanAccessAllBranches => false;
        public bool CanAccess(Guid branchId) => branchId == accessibleBranchId;
        public void RequireAccess(Guid branchId)
        {
            if (!CanAccess(branchId))
                throw new InvalidOperationException($"Branch {branchId} is not accessible.");
        }
        public bool TryRequireAccess(Guid branchId) => CanAccess(branchId);
    }

    private sealed class IntegrationFakePermissionResolver : IPermissionResolver
    {
        public bool GrantAll { get; set; } = true;
        public Task<bool> HasPermissionAsync(
            Guid userId, string permissionCode, CancellationToken cancellationToken = default) =>
            Task.FromResult(GrantAll);
    }

    private sealed class IntegrationFakeIdempotencyStore : IIdempotencyStore
    {
        private readonly Dictionary<string, (string Hash, string Status)> _rows = new();

        public Task<IdempotencyClaimResult> TryClaimAsync(
            string key, string payloadHash, CancellationToken cancellationToken = default)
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

        public Task CompleteAsync(string key, string? responseReference, CancellationToken cancellationToken = default)
        {
            _rows[key] = (_rows[key].Hash, "Completed");
            return Task.CompletedTask;
        }

        public Task ReleaseAsync(string key, CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeOutbox : IOutbox
    {
        public Task EnqueueAsync(
            string eventType, string payloadJson, int version,
            string? correlationId, Guid? causationId = null,
            string? branchId = null,
            CancellationToken cancellationToken = default) =>
            Task.CompletedTask;
    }

    private sealed class IntegrationFakeSessionFactory : IDbSessionFactory
    {
        public Task<IDbSession> BeginAsync(CancellationToken cancellationToken = default) =>
            Task.FromResult<IDbSession>(new IntegrationFakeSession());

        private sealed class IntegrationFakeSession : IDbSession
        {
            public bool IsCompleted => false;
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            public Task CommitAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
            public Task RollbackAsync(CancellationToken cancellationToken = default) => Task.CompletedTask;
        }
    }

    private sealed class IntegrationFakeAuditWriter : IAuditWriter
    {
        public Task WriteAsync(
            string actorType, string? actorId, string action, string? entityType,
            string? entityId, string? branchId, string? detailsJson,
            CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    #endregion
}
