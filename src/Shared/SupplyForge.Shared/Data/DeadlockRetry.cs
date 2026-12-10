namespace SupplyForge.Shared.Data;

/// <summary>
/// D-14 §6 whole-transaction deadlock (SQL 1205) retry core. A 1205 victim's
/// ambient transaction is already rolled back by SQL Server, so retrying must
/// replay the WHOLE operation — fresh session, fresh scope, same idempotency
/// key (the rolled-back claim is simply re-claimed) — never a partial resume.
/// The deadlock predicate is supplied by the caller so this leaf project
/// needs no SQL client dependency.
/// </summary>
public static class DeadlockRetry
{
    public const int DefaultMaxRetries = 5;

    public static Task RunAsync(
        Func<CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunAsyncCore(operation, isDeadlock, maxRetries, ct);

    public static Task<T> RunAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunAsyncCore(operation, isDeadlock, maxRetries, ct);

    /// <summary>
    /// Attempt-aware variant: attempt 0 lets the caller run in its ambient
    /// scope/context (happy-path semantics for same-context callers are
    /// unchanged); attempts &gt; 0 are reserved for fresh-scope replays after a
    /// genuine 1205, where the victim context's tracked entities are stale.
    /// </summary>
    public static Task RunAsync(
        Func<int, CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunAsyncCore(operation, isDeadlock, maxRetries, ct);

    public static Task<T> RunAsync<T>(
        Func<int, CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
        => RunAsyncCore(operation, isDeadlock, maxRetries, ct);

    private static async Task RunAsyncCore(
        Func<int, CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await operation(attempt, ct);
                return;
            }
            catch (Exception ex) when (attempt < maxRetries - 1 && isDeadlock(ex))
            {
                await Task.Delay(Random.Shared.Next(10, 50), ct);
            }
        }
    }

    private static async Task<T> RunAsyncCore<T>(
        Func<int, CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(attempt, ct);
            }
            catch (Exception ex) when (attempt < maxRetries - 1 && isDeadlock(ex))
            {
                await Task.Delay(Random.Shared.Next(10, 50), ct);
            }
        }
    }

    private static async Task RunAsyncCore(
        Func<CancellationToken, Task> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                await operation(ct);
                return;
            }
            catch (Exception ex) when (attempt < maxRetries - 1 && isDeadlock(ex))
            {
                // 1205 victim: the ambient TXN is already rolled back. Retry the
                // WHOLE operation with bounded backoff (D-14 §6).
                await Task.Delay(Random.Shared.Next(10, 50), ct);
            }
        }
    }

    private static async Task<T> RunAsyncCore<T>(
        Func<CancellationToken, Task<T>> operation,
        Func<Exception, bool> isDeadlock,
        int maxRetries,
        CancellationToken ct)
    {
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                return await operation(ct);
            }
            catch (Exception ex) when (attempt < maxRetries - 1 && isDeadlock(ex))
            {
                await Task.Delay(Random.Shared.Next(10, 50), ct);
            }
        }
    }
}
