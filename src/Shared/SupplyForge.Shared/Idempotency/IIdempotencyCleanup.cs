namespace SupplyForge.Shared.Idempotency;

/// <summary>
/// IDEM-06: reclamation of expired, completed idempotency keys. Implemented by the
/// Platform Core store; the host runs a background sweeper that calls this on an
/// interval. Kept separate from <see cref="IIdempotencyStore"/> so in-memory fakes
/// used by module unit/integration tests are not forced to implement cleanup.
/// </summary>
public interface IIdempotencyCleanup
{
    /// <summary>
    /// Delete up to <paramref name="batchSize"/> completed keys whose
    /// <c>ExpiresAt</c> is at or before now. Only <c>Completed</c> rows with a
    /// non-null, elapsed <c>ExpiresAt</c> are eligible — in-progress operations are
    /// never touched (IDEM-06: never prematurely expire an active operation).
    /// <para>
    /// The delete is a single conditional set-based statement, so concurrent
    /// reclaim attempts are safe: exactly one caller removes each eligible row and
    /// the others observe zero rows for it — no double execution is introduced and
    /// no excessive row locking occurs.
    /// </para>
    /// </summary>
    /// <returns>The number of rows actually deleted by this call.</returns>
    Task<int> CleanupExpiredAsync(int batchSize, CancellationToken cancellationToken = default);
}