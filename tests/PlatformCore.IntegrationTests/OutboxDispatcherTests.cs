using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using SupplyForge.Integrations.Domain;
using SupplyForge.Integrations.Infrastructure.Data;
using SupplyForge.Integrations.Infrastructure.Outbox;
using SupplyForge.Shared.Outbox;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// OUT-02 / OUT-03 / OUT-04 / OUT-06 / OUT-07 / MOD-TXN-02 / MOD-TXN-03 / INT-003:
/// real SQL Server integration tests for the outbox dispatcher against a
/// throwaway database (NFR-050). Each test class gets its own cloned database;
/// tests run sequentially (xunit.runner.json) and clean up their rows by a
/// unique event type. The dispatcher is constructed directly (no hosted worker)
/// so a sweep is deterministic; the concurrency test races two dispatchers on
/// separate connections to prove safe claiming.
/// </summary>
public class OutboxDispatcherTests : IAsyncLifetime
{
    private string _dbName = string.Empty;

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
        _dbName = ThrowawayDatabase.NewName("PlatOutbox");
        await ThrowawayDatabase.CreateClonedAsync(_dbName);
    }

    public async Task DisposeAsync() => await ThrowawayDatabase.DropAsync(_dbName);

    private static string NewType(string tag) => $"outbox.test.{tag}_{Guid.NewGuid():N}";

    private static OutboxOptions TestOptions(
        int maxAttempts = 5,
        int batchSize = 20,
        TimeSpan? baseDelay = null,
        TimeSpan? maxDelay = null) => new()
        {
            MaxAttempts = maxAttempts,
            BatchSize = batchSize,
            RetryBaseDelay = baseDelay ?? TimeSpan.FromMilliseconds(1),
            RetryMaxDelay = maxDelay ?? TimeSpan.FromMilliseconds(5),
            InFlightLease = TimeSpan.FromHours(1),
            PollInterval = TimeSpan.FromSeconds(1),
        };

    private static OutboxDispatcher CreateDispatcher(
        IntegrationsDbContext db, TestClock clock, OutboxOptions options, params IOutboxConsumer[] consumers) =>
        new(db, consumers, clock, options, NullLogger<OutboxDispatcher>.Instance);

    // --- enqueue / seed / read helpers (each opens its own connection) ---

    private static async Task<Guid> EnqueueAsync(
        string dbName, TestClock clock, string eventType,
        string? correlation = null, Guid? causation = null, string? branch = null)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        var outbox = new Outbox(db, clock);
        await using var tx = await db.Database.BeginTransactionAsync();
        await outbox.EnqueueAsync(eventType, "{\"v\":1}", 1, correlation, causation, branch);
        await tx.CommitAsync();
        return (await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.EventType == eventType)).Id;
    }

    private static async Task SeedManyAsync(string dbName, TestClock clock, string eventType, int count)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        var outbox = new Outbox(db, clock);
        await using var tx = await db.Database.BeginTransactionAsync();
        for (var i = 0; i < count; i++)
        {
            await outbox.EnqueueAsync(eventType, $"{{\"i\":{i}}}", 1, null);
        }

        await tx.CommitAsync();
    }

    private static async Task<OutboxMessage> GetOutboxAsync(string dbName, Guid id)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        return await db.OutboxMessages.AsNoTracking().SingleAsync(x => x.Id == id);
    }

    private static async Task<InboxMessage?> GetInboxAsync(string dbName, Guid id)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        return await db.InboxMessages.AsNoTracking().SingleOrDefaultAsync(x => x.Id == id);
    }

    private static async Task<bool> AnyPendingAsync(string dbName, string eventType)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        return await db.OutboxMessages.AsNoTracking()
            .AnyAsync(x => x.EventType == eventType && x.Status == "Pending");
    }

    private static async Task CleanupAsync(string dbName, string eventType)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        await db.InboxMessages.Where(x => x.EventType == eventType).ExecuteDeleteAsync();
        await db.OutboxMessages.Where(x => x.EventType == eventType).ExecuteDeleteAsync();
    }

    /// <summary>
    /// Batch D.2: reset a row to the post-crash state — Outbox=Processing with
    /// a stale claim, Inbox=Received — to simulate a crash between a successful
    /// consumer call and the processed-mark commit.
    /// </summary>
    private static async Task SetCrashWindowAsync(string dbName, Guid id, DateTimeOffset claimedAt)
    {
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(dbName));
        await db.OutboxMessages.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, "Processing")
            .SetProperty(x => x.ClaimedAt, claimedAt)
            .SetProperty(x => x.ClaimId, Guid.NewGuid())
            .SetProperty(x => x.ProcessedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.NextAttemptAt, (DateTimeOffset?)null));
        await db.InboxMessages.Where(x => x.Id == id).ExecuteUpdateAsync(s => s
            .SetProperty(x => x.Status, "Received")
            .SetProperty(x => x.ProcessedAt, (DateTimeOffset?)null)
            .SetProperty(x => x.LastError, (string?)null));
    }

    [Fact]
    public async Task OUT_03_Dispatch_SuccessfulDelivery_MarksProcessed()
    {
        var type = NewType("ok");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type, correlation: "corr-1");
        var consumer = new RecordingConsumer(type);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(), consumer);

        var delivered = await dispatcher.DispatchOnceAsync();

        Assert.Equal(1, delivered);
        Assert.Equal(1, consumer.Invocations);

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", outbox.Status);
        Assert.NotNull(outbox.ProcessedAt);
        Assert.Null(outbox.ClaimedAt);
        Assert.Equal(1, outbox.AttemptCount);

        var inbox = await GetInboxAsync(_dbName, id);
        Assert.NotNull(inbox);
        Assert.Equal("Processed", inbox!.Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_ConcurrentWorkers_NoDoubleProcessing()
    {
        // Two dispatchers on separate connections race for the same rows with
        // BatchSize = 1. UPDLOCK + READPAST must guarantee each row is claimed
        // by exactly one worker, so every message is delivered exactly once.
        var type = NewType("conc");
        var clock = new TestClock();
        const int count = 12;
        await SeedManyAsync(_dbName, clock, type, count);
        var consumer = new RecordingConsumer(type);

        await using var db1 = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        await using var db2 = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var d1 = CreateDispatcher(db1, clock, TestOptions(batchSize: 1), consumer);
        var d2 = CreateDispatcher(db2, clock, TestOptions(batchSize: 1), consumer);

        var guard = 0;
        while (await AnyPendingAsync(_dbName, type) && guard++ < 200)
        {
            await Task.WhenAll(d1.DispatchOnceAsync(), d2.DispatchOnceAsync());
        }

        Assert.Equal(count, consumer.Invocations);
        // No duplicate deliveries: distinct event ids in the consumer log.
        Assert.Equal(count, consumer.Received.Select(e => e.EventId).Distinct().Count());

        await using var check = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var rows = await check.OutboxMessages.AsNoTracking().Where(x => x.EventType == type).ToListAsync();
        Assert.Equal(count, rows.Count);
        Assert.All(rows, r => Assert.Equal("Processed", r.Status));

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_03_Retry_ThenSuccess()
    {
        var type = NewType("retry");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        var consumer = new RecordingConsumer(type, failFirst: 2);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(maxAttempts: 5), consumer);

        // Attempt 1 fails → Pending with a future NextAttemptAt.
        Assert.Equal(0, await dispatcher.DispatchOnceAsync());
        var afterFirst = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Pending", afterFirst.Status);
        Assert.NotNull(afterFirst.NextAttemptAt);
        Assert.Equal(1, afterFirst.AttemptCount);

        // Advance past the backoff and retry.
        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        Assert.Equal(0, await dispatcher.DispatchOnceAsync());

        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        Assert.Equal(1, await dispatcher.DispatchOnceAsync());

        var final = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", final.Status);
        Assert.Equal(3, final.AttemptCount);
        Assert.Equal(3, consumer.Invocations);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_03_DeadLetter_AfterMaxAttempts()
    {
        var type = NewType("dead");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        var consumer = new RecordingConsumer(type, failFirst: int.MaxValue);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(maxAttempts: 3), consumer);

        for (var i = 0; i < 3; i++)
        {
            Assert.Equal(0, await dispatcher.DispatchOnceAsync());
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
        }

        var dead = await GetOutboxAsync(_dbName, id);
        Assert.Equal("DeadLetter", dead.Status);
        Assert.Null(dead.NextAttemptAt);
        Assert.Equal(3, dead.AttemptCount);
        Assert.NotNull(dead.LastError);
        Assert.Equal(3, consumer.Invocations);

        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Failed", inbox!.Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_03_ManualRetry_DeadLetterToPending_ThenDelivers()
    {
        var type = NewType("manual");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        // Fails the first 3 attempts (dead-letter at MaxAttempts = 3), then
        // succeeds on the 4th — reached only via manual retry.
        var consumer = new RecordingConsumer(type, failFirst: 3);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(maxAttempts: 3), consumer);

        for (var i = 0; i < 3; i++)
        {
            await dispatcher.DispatchOnceAsync();
            clock.UtcNow = clock.UtcNow.AddSeconds(1);
        }

        Assert.Equal("DeadLetter", (await GetOutboxAsync(_dbName, id)).Status);

        // Manual retry requeues with a fresh budget, preserving identity.
        Assert.True(await dispatcher.RetryDeadLetterAsync(id));
        var requeued = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Pending", requeued.Status);
        Assert.Equal(0, requeued.AttemptCount);
        Assert.Null(requeued.NextAttemptAt);
        Assert.Equal(id, requeued.Id);

        // A non-dead-lettered (or unknown) id is not requeued.
        Assert.False(await dispatcher.RetryDeadLetterAsync(id));

        clock.UtcNow = clock.UtcNow.AddSeconds(1);
        Assert.Equal(1, await dispatcher.DispatchOnceAsync());

        var final = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", final.Status);
        Assert.Equal(4, consumer.Invocations);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_DuplicateDelivery_IdempotentConsumer_NotReinvoked()
    {
        // Failure window: delivery succeeded but the processed-mark did not
        // commit (crash). The row is reclaimed and re-delivered; the inbox
        // dedupe must prevent a second consumer invocation (at-least-once,
        // consumer effectively once here).
        var type = NewType("dup");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        var consumer = new RecordingConsumer(type);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(), consumer);

        Assert.Equal(1, await dispatcher.DispatchOnceAsync());
        Assert.Equal(1, consumer.Invocations);

        // Simulate the crash: outbox row back to Pending, inbox still Processed.
        await using (var sim = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            await sim.OutboxMessages
                .Where(x => x.Id == id)
                .ExecuteUpdateAsync(s => s
                    .SetProperty(x => x.Status, "Pending")
                    .SetProperty(x => x.ClaimedAt, (DateTimeOffset?)null)
                    .SetProperty(x => x.ProcessedAt, (DateTimeOffset?)null));
        }

        Assert.Equal(0, await dispatcher.DispatchOnceAsync());
        Assert.Equal(1, consumer.Invocations); // deduped — not re-invoked
        Assert.Equal("Processed", (await GetOutboxAsync(_dbName, id)).Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_Inbox_TryRegister_DedupesByMessageId()
    {
        var id = Guid.NewGuid();
        var type = NewType("inbox");
        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var inbox = new Outbox(db, TimeProvider.System);

        Assert.True(await inbox.TryRegisterAsync(id, type, "{\"v\":1}"));
        Assert.False(await inbox.TryRegisterAsync(id, type, "{\"v\":1}"));

        var row = await db.InboxMessages.AsNoTracking().SingleAsync(x => x.Id == id);
        Assert.Equal("Received", row.Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task MOD_TXN_03_TransactionRollback_NoDispatch()
    {
        // OUT-01 / MOD-TXN-03: an enqueued row rolled back with its domain
        // change never becomes claimable — the worker only sees committed rows.
        var type = NewType("rollback");
        var clock = new TestClock();
        await using (var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            var outbox = new Outbox(db, clock);
            await using var tx = await db.Database.BeginTransactionAsync();
            await outbox.EnqueueAsync(type, "{\"v\":1}", 1, null);
            await tx.RollbackAsync();
        }

        var consumer = new RecordingConsumer(type);
        await using var dispatcherDb = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(dispatcherDb, clock, TestOptions(), consumer);

        Assert.Equal(0, await dispatcher.DispatchOnceAsync());
        Assert.Equal(0, consumer.Invocations);

        await using var check = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        Assert.False(await check.OutboxMessages.AsNoTracking().AnyAsync(x => x.EventType == type));

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_04_OUT_06_EventMetadata_AndCorrelationCausation_Preserved()
    {
        var type = NewType("meta");
        var clock = new TestClock();
        var causation = Guid.NewGuid();
        var id = await EnqueueAsync(_dbName, clock, type, correlation: "corr-meta", causation: causation, branch: "BR-1");
        var consumer = new RecordingConsumer(type);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(), consumer);
        await dispatcher.DispatchOnceAsync();

        var env = Assert.Single(consumer.Received);
        Assert.Equal(id, env.EventId);
        Assert.Equal(type, env.Type);
        Assert.Equal(1, env.Version);
        Assert.Equal("corr-meta", env.CorrelationId);
        Assert.Equal(causation, env.CausationId);
        Assert.Equal("BR-1", env.BranchId);
        Assert.Equal("{\"v\":1}", env.Payload);
        Assert.Equal(clock.UtcNow, env.OccurredAt);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public void INT_003_ComputeBackoff_GrowsAndCaps()
    {
        var b1 = OutboxOptions.ComputeBackoff(1, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
        var b3 = OutboxOptions.ComputeBackoff(3, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));
        var bBig = OutboxOptions.ComputeBackoff(50, TimeSpan.FromSeconds(1), TimeSpan.FromMinutes(5));

        Assert.True(b1 >= TimeSpan.FromSeconds(1) && b1 < TimeSpan.FromSeconds(1.5));
        Assert.True(b3 >= TimeSpan.FromSeconds(4) && b3 < TimeSpan.FromSeconds(5));
        // Capped at maxDelay (+ up to 20% jitter).
        Assert.True(bBig >= TimeSpan.FromMinutes(5) && bBig < TimeSpan.FromMinutes(6));
    }

    [Fact]
    public async Task OUT_02_StaleWorker_CannotOverwriteProcessed()
    {
        // Batch D.1 / audit F-1 (success direction): Worker A claims a message
        // and blocks in the consumer. A's lease expires; Worker B reclaims and
        // re-claims it (a NEW ClaimId) and completes it. A's late MarkProcessed
        // with the stale ClaimId must be rejected — B's Processed state and the
        // Inbox must remain intact.
        var type = NewType("stale-ok");
        var clockA = new TestClock();
        var id = await EnqueueAsync(_dbName, clockA, type);
        var blocking = new BlockingConsumer(type);

        await using var dbA = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherA = CreateDispatcher(dbA, clockA, TestOptions(), blocking);
        var aTask = dispatcherA.DispatchOnceAsync();

        // Wait until A has claimed AND is blocked inside the consumer (inbox
        // already inserted as Received) before B runs.
        await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var lease = TestOptions().InFlightLease;
        var clockB = new TestClock { UtcNow = clockA.UtcNow.Add(lease).AddSeconds(1) };
        var bConsumer = new RecordingConsumer(type);
        await using var dbB = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherB = CreateDispatcher(dbB, clockB, TestOptions(), bConsumer);
        Assert.Equal(1, await dispatcherB.DispatchOnceAsync());
        Assert.Equal(1, bConsumer.Invocations);

        // A's consumer now returns; A tries to mark Processed with the stale
        // token — it must be rejected (0 delivered) and change nothing.
        blocking.ReleaseNow();
        Assert.Equal(0, await aTask);

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", outbox.Status);
        Assert.Null(outbox.ClaimId);
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Processed", inbox!.Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_StaleWorker_CannotOverwriteFailure()
    {
        // Batch D.1 / audit F-1 (failure direction): A claims and blocks; B
        // reclaims, re-claims, and FAILS (Pending, attempt 2). A's late
        // MarkFailed with the stale ClaimId must be rejected — B's Pending
        // state and the Inbox failure must remain intact.
        var type = NewType("stale-fail");
        var clockA = new TestClock();
        var id = await EnqueueAsync(_dbName, clockA, type);
        var blocking = new BlockingFailConsumer(type);

        await using var dbA = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherA = CreateDispatcher(dbA, clockA, TestOptions(maxAttempts: 5), blocking);
        var aTask = dispatcherA.DispatchOnceAsync();

        await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(10));

        var lease = TestOptions().InFlightLease;
        var clockB = new TestClock { UtcNow = clockA.UtcNow.Add(lease).AddSeconds(1) };
        var bConsumer = new FailConsumer(type);
        await using var dbB = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherB = CreateDispatcher(dbB, clockB, TestOptions(maxAttempts: 5), bConsumer);
        Assert.Equal(0, await dispatcherB.DispatchOnceAsync());

        var afterB = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Pending", afterB.Status);
        Assert.Equal(2, afterB.AttemptCount);

        // A's consumer now fails; A tries MarkFailed with the stale token.
        blocking.ReleaseNow();
        Assert.Equal(0, await aTask);

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Pending", outbox.Status);
        Assert.Equal(2, outbox.AttemptCount); // B's state preserved
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Failed", inbox!.Status); // B's failure recorded, not overwritten

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_CrashWindow_InboxReceived_Redelivers()
    {
        // Batch D.2: the real at-least-once crash window. The consumer succeeds
        // but the process crashes before MarkProcessed commits, leaving
        // Outbox=Processing (claimed) and Inbox=Received. On reclaim +
        // redelivery the consumer is invoked a SECOND time (duplicate) — the
        // documented at-least-once behavior; a real consumer must be idempotent
        // by EventId (OUT-02).
        var type = NewType("crashwin");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        var consumer = new RecordingConsumer(type);

        await using (var db1 = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            var d1 = CreateDispatcher(db1, clock, TestOptions(), consumer);
            Assert.Equal(1, await d1.DispatchOnceAsync());
        }

        Assert.Equal(1, consumer.Invocations);

        // Simulate the crash: Outbox back to Processing (stale claim), Inbox to
        // Received (inserted before delivery, never marked).
        await SetCrashWindowAsync(_dbName, id, clock.UtcNow.AddSeconds(-1));

        // B runs with a clock past the lease: reclaim → claim → Inbox=Received
        // → re-invoke consumer → MarkProcessed.
        var lease = TestOptions().InFlightLease;
        var clockB = new TestClock { UtcNow = clock.UtcNow.Add(lease).AddSeconds(1) };
        await using (var db2 = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName)))
        {
            var d2 = CreateDispatcher(db2, clockB, TestOptions(), consumer);
            Assert.Equal(1, await d2.DispatchOnceAsync());
        }

        // At-least-once: the consumer ran twice for the same EventId.
        Assert.Equal(2, consumer.Invocations);
        Assert.Equal(2, consumer.Received.Count);
        Assert.All(consumer.Received, e => Assert.Equal(id, e.EventId));

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", outbox.Status);
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Processed", inbox!.Status);

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task MOD_TXN_InboxUpdateFails_AtomicRollback()
    {
        // Batch D.2: failure injection at the DB boundary. A trigger makes the
        // Inbox UPDATE throw AFTER the Outbox UPDATE has succeeded inside the
        // same transaction. The whole transaction must roll back: Outbox stays
        // Processing (not Processed) and Inbox stays Received (not Processed).
        var type = NewType("atomfail");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        var consumer = new RecordingConsumer(type);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        await db.Database.ExecuteSqlRawAsync(
            "CREATE TRIGGER trg_d2_inbox_fail ON integrations.InboxMessage " +
            "AFTER UPDATE AS THROW 50000, 'injected inbox update failure', 1;");
        try
        {
            var dispatcher = CreateDispatcher(db, clock, TestOptions(), consumer);
            Assert.Equal(0, await dispatcher.DispatchOnceAsync()); // row left Processing
        }
        finally
        {
            await db.Database.ExecuteSqlRawAsync("DROP TRIGGER integrations.trg_d2_inbox_fail;");
        }

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processing", outbox.Status); // Outbox UPDATE rolled back
        Assert.NotNull(outbox.ClaimId);
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Received", inbox!.Status); // Inbox UPDATE rolled back

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task MOD_TXN_CancellationBeforeMark_LeavesRowProcessing()
    {
        // Batch D.2: cancellation BEFORE the outcome mark. The consumer cancels
        // the token and returns; MarkProcessed then runs with a cancelled token
        // and the mark transaction never commits. The row stays Processing (the
        // claim is intact and a later sweep reclaims it); Inbox stays Received.
        // SCOPE: this is cancellation-before-mark, NOT cancellation during the
        // Outbox/Inbox transaction — that mid-transaction path remains untested
        // (a reliable SQL-level cancel needs a production seam, which is out of
        // scope for D.2).
        var type = NewType("cancel");
        var clock = new TestClock();
        var id = await EnqueueAsync(_dbName, clock, type);
        using var cts = new CancellationTokenSource();
        var consumer = new CancelOnEnterConsumer(type, cts);

        await using var db = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcher = CreateDispatcher(db, clock, TestOptions(), consumer);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => dispatcher.DispatchOnceAsync(cts.Token));

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processing", outbox.Status); // claim intact, mark never committed
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Received", inbox!.Status); // never marked

        await CleanupAsync(_dbName, type);
    }

    [Fact]
    public async Task OUT_02_SlowConsumer_LeaseExpiry_DuplicateButFenced()
    {
        // Batch D.2: a consumer that exceeds InFlightLease. A claims and blocks;
        // B reclaims and re-claims (new ClaimId) and completes. The consumer
        // runs TWICE (duplicate execution is possible), but A's late
        // MarkProcessed with the stale ClaimId cannot overwrite B's state.
        var type = NewType("slow");
        var clockA = new TestClock();
        var id = await EnqueueAsync(_dbName, clockA, type);
        var blocking = new BlockingConsumer(type);

        await using var dbA = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherA = CreateDispatcher(dbA, clockA, TestOptions(), blocking);
        var aTask = dispatcherA.DispatchOnceAsync();
        await blocking.Entered.WaitAsync(TimeSpan.FromSeconds(10)); // A is inside the consumer

        var lease = TestOptions().InFlightLease;
        var clockB = new TestClock { UtcNow = clockA.UtcNow.Add(lease).AddSeconds(1) };
        var bConsumer = new RecordingConsumer(type);
        await using var dbB = new IntegrationsDbContext(ThrowawayDatabase.Integrations(_dbName));
        var dispatcherB = CreateDispatcher(dbB, clockB, TestOptions(), bConsumer);
        Assert.Equal(1, await dispatcherB.DispatchOnceAsync());
        Assert.Equal(1, bConsumer.Invocations); // B ran

        blocking.ReleaseNow();
        Assert.Equal(0, await aTask); // A's late mark rejected (stale ClaimId)

        // Duplicate execution: A (blocking) + B (recording) = 2 consumer runs.
        Assert.Equal(1, blocking.Invocations);
        Assert.Equal(1, bConsumer.Invocations);

        var outbox = await GetOutboxAsync(_dbName, id);
        Assert.Equal("Processed", outbox.Status); // B's result, not overwritten by A
        Assert.Null(outbox.ClaimId);
        var inbox = await GetInboxAsync(_dbName, id);
        Assert.Equal("Processed", inbox!.Status);

        await CleanupAsync(_dbName, type);
    }

    private sealed class TestClock : TimeProvider
    {
        public DateTimeOffset UtcNow { get; set; } = DateTimeOffset.UtcNow;
        public override DateTimeOffset GetUtcNow() => UtcNow;
    }

    private sealed class RecordingConsumer : IOutboxConsumer
    {
        private int _count;
        public string EventType { get; }
        public int FailFirst { get; }
        public List<OutboxEventEnvelope> Received { get; } = [];
        public int Invocations => Volatile.Read(ref _count);

        public RecordingConsumer(string eventType, int failFirst = 0)
        {
            EventType = eventType;
            FailFirst = failFirst;
        }

        public Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken cancellationToken = default)
        {
            var n = Interlocked.Increment(ref _count);
            lock (Received)
            {
                Received.Add(envelope);
            }

            if (n <= FailFirst)
            {
                throw new InvalidOperationException($"simulated failure {n}");
            }

            return Task.CompletedTask;
        }
    }

    /// <summary>Blocks inside HandleAsync until ReleaseNow, then succeeds.</summary>
    private sealed class BlockingConsumer : IOutboxConsumer
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _count;
        public string EventType { get; }
        public Task Entered => _entered.Task;
        public int Invocations => Volatile.Read(ref _count);
        public BlockingConsumer(string eventType) => EventType = eventType;
        public void ReleaseNow() => _release.TrySetResult();
        public async Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken ct = default)
        {
            Interlocked.Increment(ref _count);
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);
        }
    }

    /// <summary>Blocks inside HandleAsync until ReleaseNow, then fails.</summary>
    private sealed class BlockingFailConsumer : IOutboxConsumer
    {
        private readonly TaskCompletionSource _entered = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _release = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string EventType { get; }
        public Task Entered => _entered.Task;
        public BlockingFailConsumer(string eventType) => EventType = eventType;
        public void ReleaseNow() => _release.TrySetResult();
        public async Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken ct = default)
        {
            _entered.TrySetResult();
            await _release.Task.WaitAsync(ct);
            throw new InvalidOperationException("simulated stale failure");
        }
    }

    /// <summary>Always fails immediately.</summary>
    private sealed class FailConsumer : IOutboxConsumer
    {
        public string EventType { get; }
        public FailConsumer(string eventType) => EventType = eventType;
        public Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken ct = default)
            => Task.FromException(new InvalidOperationException("simulated failure"));
    }

    /// <summary>Cancels the shared token on entry, then returns success.</summary>
    private sealed class CancelOnEnterConsumer : IOutboxConsumer
    {
        private readonly CancellationTokenSource _cts;
        public string EventType { get; }
        public CancelOnEnterConsumer(string eventType, CancellationTokenSource cts)
        {
            EventType = eventType;
            _cts = cts;
        }

        public Task HandleAsync(OutboxEventEnvelope envelope, CancellationToken ct = default)
        {
            _cts.Cancel();
            return Task.CompletedTask;
        }
    }
}