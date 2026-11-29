namespace SupplyForge.Host.Integrations;

/// <summary>
/// PLT-071 / INV-060 / INV-061: replenishment worker knobs. Bound and
/// validated at startup so an invalid value fails closed before traffic is
/// served (same pattern as OutboxOptions).
/// </summary>
public sealed class ReplenishmentOptions
{
    public const string SectionName = "Replenishment";

    /// <summary>Interval between replenishment sweeps.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromMinutes(5);

    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "Replenishment:PollInterval must be greater than zero.");
        }
    }
}
