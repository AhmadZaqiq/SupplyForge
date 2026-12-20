using SupplyForge.Inventory.Infrastructure;

namespace SupplyForge.Inventory.UnitTests;

/// <summary>
/// D-14 §6: a 1205 deadlock victim's transaction is already rolled back, so the
/// whole reservation operation must be retried in a fresh ambient transaction with
/// bounded backoff. These tests exercise the retry loop deterministically with an
/// injected deadlock predicate (forcing a real SQL Server deadlock is
/// nondeterministic and would be flaky).
/// </summary>
public sealed class DeadlockRetryTests
{
    private static readonly Func<Exception, bool> AlwaysDeadlock = _ => true;
    private static readonly Func<Exception, bool> NeverDeadlock = _ => false;

    [Fact]
    public async Task D14_Unit_Deadlock_RetriesWholeOperation_ThenSucceeds()
    {
        int calls = 0;
        async Task Operation(CancellationToken ct)
        {
            calls++;
            if (calls < 3)
            {
                throw new InvalidOperationException("deadlock victim (1205)");
            }
            await Task.CompletedTask;
        }

        await ReservationService.RunWithDeadlockRetryAsync(Operation, AlwaysDeadlock, maxRetries: 5, CancellationToken.None);

        Assert.Equal(3, calls);
    }

    [Fact]
    public async Task D14_Unit_Deadlock_GenericRetries_ThenReturnsValue()
    {
        int calls = 0;
        Task<int> Operation(CancellationToken ct)
        {
            calls++;
            return calls < 2
                ? throw new InvalidOperationException("deadlock victim (1205)")
                : Task.FromResult(42);
        }

        int result = await ReservationService.RunWithDeadlockRetryAsync(Operation, AlwaysDeadlock, maxRetries: 5, CancellationToken.None);

        Assert.Equal(42, result);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task D14_Unit_NonDeadlock_DoesNotRetry()
    {
        int calls = 0;
        async Task Operation(CancellationToken ct)
        {
            calls++;
            throw new InvalidOperationException("terminal failure");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ReservationService.RunWithDeadlockRetryAsync(Operation, NeverDeadlock, maxRetries: 5, CancellationToken.None));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task D14_Unit_Deadlock_ExceedsBound_Throws()
    {
        int calls = 0;
        async Task Operation(CancellationToken ct)
        {
            calls++;
            throw new InvalidOperationException("deadlock victim (1205)");
        }

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => ReservationService.RunWithDeadlockRetryAsync(Operation, AlwaysDeadlock, maxRetries: 3, CancellationToken.None));

        Assert.Equal(3, calls);
    }
}