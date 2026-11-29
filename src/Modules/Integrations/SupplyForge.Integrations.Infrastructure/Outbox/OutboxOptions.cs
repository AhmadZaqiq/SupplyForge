namespace SupplyForge.Integrations.Infrastructure.Outbox;

/// <summary>
/// OUT-03 / INT-003: dispatcher knobs. Defaults mirror the email retry
/// pipeline (<c>EmailOptions</c> / <c>NotificationDeliveryService</c>) so the
/// two retry paths behave consistently. Bound and validated at Host startup
/// (an invalid value fails closed before any traffic is served).
/// </summary>
public sealed class OutboxOptions
{
    public const string SectionName = "Outbox";

    /// <summary>INT-003: attempts before a row is dead-lettered (OUT-03).</summary>
    public int MaxAttempts { get; set; } = 5;

    /// <summary>INT-003: first backoff delay; doubles each attempt.</summary>
    public TimeSpan RetryBaseDelay { get; set; } = TimeSpan.FromSeconds(1);

    /// <summary>INT-003: backoff cap before jitter.</summary>
    public TimeSpan RetryMaxDelay { get; set; } = TimeSpan.FromMinutes(5);

    /// <summary>Rows claimed per sweep.</summary>
    public int BatchSize { get; set; } = 20;

    /// <summary>Hosted-worker poll interval.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromSeconds(5);

    /// <summary>
    /// OUT-02: how long a claimed (<c>Processing</c>) row is leased before a
    /// crashed attempt's row is reclaimed. Must comfortably exceed the longest
    /// consumer call so a slow (but live) attempt is never double-processed.
    /// </summary>
    public TimeSpan InFlightLease { get; set; } = TimeSpan.FromMinutes(2);

    /// <summary>INT-003 jitter: up to +20% on top of the backoff delay.</summary>
    public const double JitterFraction = 0.2;

    public void Validate()
    {
        if (MaxAttempts < 1)
        {
            throw new InvalidOperationException("Outbox:MaxAttempts must be at least 1.");
        }

        if (BatchSize < 1)
        {
            throw new InvalidOperationException("Outbox:BatchSize must be at least 1.");
        }

        if (RetryBaseDelay <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Outbox:RetryBaseDelay must be greater than zero.");
        }

        if (RetryMaxDelay < RetryBaseDelay)
        {
            throw new InvalidOperationException(
                "Outbox:RetryMaxDelay must be at least Outbox:RetryBaseDelay.");
        }

        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Outbox:PollingInterval must be greater than zero.");
        }

        if (InFlightLease <= TimeSpan.Zero)
        {
            throw new InvalidOperationException("Outbox:InFlightLease must be greater than zero.");
        }
    }

    /// <summary>
    /// INT-003 exponential backoff + jitter: <c>base · 2^(n−1)</c> capped at
    /// <paramref name="maxDelay"/>, plus up to +20% jitter so retries from a
    /// failure burst never align. Public static for direct unit coverage of the
    /// curve (same formula as the email retry path).
    /// </summary>
    public static TimeSpan ComputeBackoff(int attempts, TimeSpan baseDelay, TimeSpan maxDelay)
    {
        var exponent = Math.Min(Math.Max(attempts, 1) - 1, 30);
        var raw = baseDelay.Ticks * Math.Pow(2, exponent);
        var capped = Math.Min(raw, maxDelay.Ticks);
        var jitter = capped * JitterFraction * Random.Shared.NextDouble();
        return TimeSpan.FromTicks((long)(capped + jitter));
    }
}