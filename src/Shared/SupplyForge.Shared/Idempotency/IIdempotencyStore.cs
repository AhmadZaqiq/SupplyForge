namespace SupplyForge.Shared.Idempotency;

/// <summary>
/// MOD-1a: IdempotencyKey is a shared table owned by Platform Core infrastructure.
/// </summary>
public interface IIdempotencyStore
{
    /// <summary>
    /// Try to claim a key for this payload hash.
    /// Returns <see cref="IdempotencyClaimStatus.Claimed"/> if the key was created for this request.
    /// Returns <see cref="IdempotencyClaimStatus.AlreadyCompleted"/> if the key exists with "Completed" status and same payload hash.
    /// Returns <see cref="IdempotencyClaimStatus.PayloadMismatch"/> if the key exists with a different payload hash.
    /// Returns <see cref="IdempotencyClaimStatus.InProgress"/> if the key exists with a non-completed status (concurrent request).
    /// </summary>
    /// <remarks>
    /// Under the ambient transaction model (MOD-TXN-01, ADR-003), a failed operation rolls back the idempotency claim
    /// automatically with the transaction. No explicit FailAsync is needed — retry with the same key will find no claim
    /// and claim it anew. The "Failed" status is obsolete and not used.
    /// </remarks>
    Task<IdempotencyClaimResult> TryClaimAsync(
        string key,
        string payloadHash,
        CancellationToken cancellationToken = default);

    /// <summary>
    /// IDEM-05: claim a key, and if another request is already executing it (InProgress),
    /// wait for that execution to finish and replay its stored result instead of rejecting.
    /// Exactly one execution happens; every concurrent same-key caller receives the original
    /// result (IDEM-03/05) — no double post.
    /// <para>
    /// Default implementation polls <see cref="TryClaimAsync"/> until the claim leaves the
    /// InProgress state or <paramref name="maxWait"/> elapses. If it is still InProgress at the
    /// deadline the InProgress result is returned so the caller can decide (reject or retry).
    /// Implementations that can wait natively may override this.
    /// </para>
    /// </summary>
    async Task<IdempotencyClaimResult> TryClaimOrReplayAsync(
        string key,
        string payloadHash,
        TimeSpan? maxWait = null,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + (maxWait ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await TryClaimAsync(key, payloadHash, cancellationToken);
            if (result.Status != IdempotencyClaimStatus.InProgress)
            {
                return result;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }
    }

    /// <summary>
    /// IDEM-06: claim a key with an explicit retention window. The completed key is
    /// retained for at least <paramref name="retention"/> before it becomes eligible
    /// for reclamation; the default <see cref="TryClaimAsync"/> path uses the
    /// 72-hour default. Dispatch→invoice derived keys (IDEM-07) pass ≥ 7 days.
    /// <para>
    /// Default implementation delegates to <see cref="TryClaimAsync"/> — stores that
    /// do not track expiry (e.g. in-memory fakes) inherit this and ignore retention.
    /// The real Platform Core store overrides it to persist <c>ExpiresAt</c>.
    /// </para>
    /// </summary>
    async Task<IdempotencyClaimResult> TryClaimWithRetentionAsync(
        string key,
        string payloadHash,
        TimeSpan retention,
        CancellationToken cancellationToken = default)
    {
        _ = retention;
        return await TryClaimAsync(key, payloadHash, cancellationToken);
    }

    /// <summary>
    /// IDEM-05 + IDEM-06: claim with an explicit retention window, waiting for a
    /// concurrent winner (InProgress) and replaying its result instead of
    /// rejecting. Mirrors <see cref="TryClaimOrReplayAsync"/> but polls the
    /// retention-aware claim, so dispatch→invoice derived keys (IDEM-07) keep
    /// their ≥ 7-day retention on both the claimed and the replayed path
    /// (the plain replay path delegates to <see cref="TryClaimAsync"/> with
    /// the 72-hour default).
    /// <para>
    /// Default implementation polls <see cref="TryClaimWithRetentionAsync"/>
    /// until the claim leaves the InProgress state or <paramref name="maxWait"/>
    /// elapses. If it is still InProgress at the deadline the InProgress result
    /// is returned so the caller can decide (reject or retry). Stores that track
    /// expiry override it to persist <c>ExpiresAt = now + retention</c> natively;
    /// in-memory fakes inherit this working default.
    /// </para>
    /// </summary>
    async Task<IdempotencyClaimResult> TryClaimOrReplayWithRetentionAsync(
        string key,
        string payloadHash,
        TimeSpan retention,
        TimeSpan? maxWait = null,
        CancellationToken cancellationToken = default)
    {
        var deadline = DateTime.UtcNow + (maxWait ?? TimeSpan.FromSeconds(15));
        while (true)
        {
            var result = await TryClaimWithRetentionAsync(key, payloadHash, retention, cancellationToken);
            if (result.Status != IdempotencyClaimStatus.InProgress)
            {
                return result;
            }

            if (DateTime.UtcNow >= deadline)
            {
                return result;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(25), cancellationToken);
        }
    }

    /// <summary>
    /// Mark the idempotency key as completed with the response snapshot.
    /// Called after the business operation succeeds.
    /// </summary>
    Task CompleteAsync(string key, string? responseSnapshotJson, CancellationToken cancellationToken = default);

    /// <summary>
    /// Release a claimed idempotency key so it can be claimed again.
    /// Used when the business operation fails after claiming but before completing.
    /// </summary>
    Task ReleaseAsync(string key, CancellationToken cancellationToken = default);
}

public enum IdempotencyClaimStatus
{
    Claimed,
    AlreadyCompleted,
    InProgress,
    PayloadMismatch,
}

/// <summary>
/// The outcome of an idempotency claim. <paramref name="ResponseSnapshotJson"/> carries the
/// original response snapshot (IDEM-03) when <paramref name="Status"/> is
/// <see cref="IdempotencyClaimStatus.AlreadyCompleted"/> so a replay returns the exact
/// original result; it is null otherwise.
/// </summary>
public sealed record IdempotencyClaimResult(
    IdempotencyClaimStatus Status,
    string? ResponseSnapshotJson = null);