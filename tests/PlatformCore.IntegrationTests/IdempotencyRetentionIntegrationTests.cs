using Microsoft.EntityFrameworkCore;
using SupplyForge.PlatformCore.Infrastructure.Data;
using SupplyForge.PlatformCore.Infrastructure.Services;
using SupplyForge.Shared.Idempotency;

namespace SupplyForge.PlatformCore.IntegrationTests;

/// <summary>
/// IDEM-06: idempotency-key retention and reclamation against a real SQL Server
/// throwaway database. Uses a controllable <see cref="TimeProvider"/> so the 72h
/// default and the ≥7d dispatch→invoice windows are exercised deterministically
/// without waiting real time.
/// </summary>
public sealed class IdempotencyRetentionIntegrationTests : IAsyncLifetime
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

    private Task InitializeCoreAsync()
    {
        _dbName = ThrowawayDatabase.NewName("PlatIdem");
        return ThrowawayDatabase.CreateClonedAsync(_dbName);
    }

    public Task DisposeAsync() => ThrowawayDatabase.DropAsync(_dbName);

    private PlatformSharedServices Build(TimeProvider clock)
    {
        var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        return new PlatformSharedServices(db, clock);
    }

    private async Task<DateTimeOffset?> ReadExpiresAt(string key)
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        return await db.IdempotencyKeys
            .Where(x => x.Key == key)
            .Select(x => x.ExpiresAt)
            .SingleOrDefaultAsync();
    }

    private async Task<bool> KeyExists(string key)
    {
        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        return await db.IdempotencyKeys.AnyAsync(x => x.Key == key);
    }

    [Fact]
    public async Task IDEM_06_DefaultRetention_Is72Hours()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"idem-default-{Guid.NewGuid():N}";

        var claim = await services.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);
        await services.CompleteAsync(key, "{\"ok\":true}");

        var expiresAt = await ReadExpiresAt(key);
        Assert.NotNull(expiresAt);
        // Exactly 72h from claim time (clock did not advance).
        Assert.Equal(clock.GetUtcNow().Add(TimeSpan.FromHours(72)), expiresAt!.Value);

        // 71h later: not yet expired, must survive.
        clock.Advance(TimeSpan.FromHours(71));
        var deletedEarly = await services.CleanupExpiredAsync(100);
        Assert.Equal(0, deletedEarly);
        Assert.True(await KeyExists(key));

        // 73h later: expired, reclaimed.
        clock.Advance(TimeSpan.FromHours(2));
        var deletedLate = await services.CleanupExpiredAsync(100);
        Assert.Equal(1, deletedLate);
        Assert.False(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_DispatchToInvoice_RetainedAtLeast7Days()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"invoice-generation:system:{Guid.NewGuid():N}";

        var claim = await services.TryClaimWithRetentionAsync(
            key, "hash-1", TimeSpan.FromDays(7));
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);
        await services.CompleteAsync(key, null);

        var expiresAt = await ReadExpiresAt(key);
        Assert.NotNull(expiresAt);
        Assert.Equal(clock.GetUtcNow().Add(TimeSpan.FromDays(7)), expiresAt!.Value);
        // The dispatch→invoice window (≥7d) is strictly longer than the 72h default.
        Assert.True(expiresAt.Value - clock.GetUtcNow() > TimeSpan.FromHours(72));

        // 6 days later: still retained.
        clock.Advance(TimeSpan.FromDays(6));
        Assert.Equal(0, await services.CleanupExpiredAsync(100));
        Assert.True(await KeyExists(key));

        // 8 days later: reclaimed.
        clock.Advance(TimeSpan.FromDays(2));
        Assert.Equal(1, await services.CleanupExpiredAsync(100));
        Assert.False(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_InProgressOperation_SurvivesCleanup()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"idem-inprogress-{Guid.NewGuid():N}";

        // Claimed but never completed — an active operation.
        var claim = await services.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);

        // Force its expiry into the past directly; cleanup must still not touch it
        // because it is not Completed (never prematurely expire an active op).
        await using (var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            var row = await db.IdempotencyKeys.SingleAsync(x => x.Key == key);
            row.ExpiresAt = clock.GetUtcNow().Add(-TimeSpan.FromHours(1));
            await db.SaveChangesAsync();
        }

        var deleted = await services.CleanupExpiredAsync(100);
        Assert.Equal(0, deleted);
        Assert.True(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_NullExpiry_IsNeverReclaimed()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"idem-nullexp-{Guid.NewGuid():N}";

        await services.TryClaimAsync(key, "hash-1");
        await services.CompleteAsync(key, null);

        // Clear the expiry to simulate a legacy row with unknown retention.
        await using (var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName)))
        {
            var row = await db.IdempotencyKeys.SingleAsync(x => x.Key == key);
            row.ExpiresAt = null;
            await db.SaveChangesAsync();
        }

        clock.Advance(TimeSpan.FromDays(365));
        Assert.Equal(0, await services.CleanupExpiredAsync(100));
        Assert.True(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_ConcurrentReclaim_DeletesEachExpiredRowOnce()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var key = $"idem-concurrent-{Guid.NewGuid():N}";

        var s1 = Build(clock);
        var claim = await s1.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);
        await s1.CompleteAsync(key, null);

        // Expire it.
        clock.Advance(TimeSpan.FromHours(73));

        // Two concurrent sweeps on independent contexts.
        var s2 = Build(clock);
        var s3 = Build(clock);
        var results = await Task.WhenAll(
            s2.CleanupExpiredAsync(100),
            s3.CleanupExpiredAsync(100));

        // Exactly one row existed and is now gone; the two deletes sum to 1 (no double).
        Assert.Equal(1, results[0] + results[1]);
        Assert.False(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_SnapshotReplay_AfterNormalCompletion()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"idem-replay-{Guid.NewGuid():N}";
        const string snapshot = "{\"allocationId\":\"abc\",\"amount\":100}";

        var claim = await services.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);
        await services.CompleteAsync(key, snapshot);

        // Same key + same payload replays the exact original snapshot (IDEM-03),
        // and this remains true well within the retention window.
        clock.Advance(TimeSpan.FromHours(1));
        var replay = await services.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.AlreadyCompleted, replay.Status);
        Assert.Equal(snapshot, replay.ResponseSnapshotJson);

        // A different payload is rejected (IDEM-04), not executed.
        var mismatch = await services.TryClaimAsync(key, "different");
        Assert.Equal(IdempotencyClaimStatus.PayloadMismatch, mismatch.Status);
    }

    [Fact]
    public async Task IDEM_06_CleanupRollsBackWithAmbientTransaction()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var key = $"idem-txn-{Guid.NewGuid():N}";

        var s1 = Build(clock);
        await s1.TryClaimAsync(key, "hash-1");
        await s1.CompleteAsync(key, null);
        clock.Advance(TimeSpan.FromHours(73));

        await using var db = new PlatformCoreDbContext(ThrowawayDatabase.PlatformCore(_dbName));
        var services = new PlatformSharedServices(db, clock);
        await using var tx = await db.Database.BeginTransactionAsync();
        var deleted = await services.CleanupExpiredAsync(100);
        Assert.Equal(1, deleted);
        await tx.RollbackAsync();

        // Rolled back: the expired row is still present.
        Assert.True(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_CleanupHonoursCancellationToken()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var key = $"idem-cancel-{Guid.NewGuid():N}";

        var s1 = Build(clock);
        await s1.TryClaimAsync(key, "hash-1");
        await s1.CompleteAsync(key, null);
        clock.Advance(TimeSpan.FromHours(73));

        var services = Build(clock);
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => services.CleanupExpiredAsync(100, cts.Token));

        // Nothing was deleted.
        Assert.True(await KeyExists(key));
    }

    [Fact]
    public async Task IDEM_06_TryClaimOrReplayWithRetention_ClaimedHasRetentionExpiry()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var services = Build(clock);
        var key = $"idem-replay-retention-{Guid.NewGuid():N}";

        // IDEM-05+06: the retention-aware replay claim must set ExpiresAt from
        // the requested retention (here the 7d dispatch→invoice window), not
        // the 72h TryClaimAsync default the plain replay path delegates to.
        var claim = await services.TryClaimOrReplayWithRetentionAsync(
            key, "hash-1", TimeSpan.FromDays(7));
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);
        await services.CompleteAsync(key, "{\"ok\":true}");

        var expiresAt = await ReadExpiresAt(key);
        Assert.NotNull(expiresAt);
        Assert.Equal(clock.GetUtcNow().Add(TimeSpan.FromDays(7)), expiresAt!.Value);
    }

    [Fact]
    public async Task IDEM_06_TryClaimOrReplayWithRetention_WaitsAndReplays()
    {
        var clock = new MutableTimeProvider(DateTimeOffset.UtcNow);
        var key = $"idem-replay-retention-wait-{Guid.NewGuid():N}";

        var winner = Build(clock);
        var claim = await winner.TryClaimAsync(key, "hash-1");
        Assert.Equal(IdempotencyClaimStatus.Claimed, claim.Status);

        // Loser waits (polls the retention-aware claim) instead of being
        // rejected with InProgress; when the winner completes, the loser
        // replays the original result (IDEM-03/05), with no exception.
        var loser = Build(clock);
        Task<IdempotencyClaimResult> replayTask = loser.TryClaimOrReplayWithRetentionAsync(
            key, "hash-1", TimeSpan.FromDays(7));
        await winner.CompleteAsync(key, "{\"ok\":true}");

        var replay = await replayTask.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.Equal(IdempotencyClaimStatus.AlreadyCompleted, replay.Status);
        Assert.Equal("{\"ok\":true}", replay.ResponseSnapshotJson);

        // The winner claimed via the 72h default; the replay claim must not
        // have shortened the stored expiry.
        var expiresAt = await ReadExpiresAt(key);
        Assert.NotNull(expiresAt);
        Assert.Equal(clock.GetUtcNow().Add(TimeSpan.FromHours(72)), expiresAt!.Value);
    }

    /// <summary>Controllable clock so retention windows are tested without real waits.</summary>
    private sealed class MutableTimeProvider : TimeProvider
    {
        private DateTimeOffset _now;

        public MutableTimeProvider(DateTimeOffset now) => _now = now;

        public override DateTimeOffset GetUtcNow() => _now;

        public void Advance(TimeSpan by) => _now = _now.Add(by);
    }
}