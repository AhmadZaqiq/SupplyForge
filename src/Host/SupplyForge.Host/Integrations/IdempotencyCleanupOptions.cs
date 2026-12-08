namespace SupplyForge.Host.Integrations;

/// <summary>
/// IDEM-06: idempotency-key retention sweep configuration. Defaults are the PRD
/// values — the sweep interval is operational tuning, not a business rule; the
/// retention windows themselves live on each key (<c>ExpiresAt</c>).
/// </summary>
public sealed class IdempotencyCleanupOptions
{
    /// <summary>How often the background sweeper runs.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(15);

    /// <summary>Maximum rows reclaimed per sweep (bounded to avoid long locks).</summary>
    public int BatchSize { get; set; } = 500;
}