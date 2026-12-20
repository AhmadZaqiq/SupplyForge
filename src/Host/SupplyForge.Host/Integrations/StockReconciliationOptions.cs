namespace SupplyForge.Host.Integrations;

/// <summary>
/// INV-011 / PLT-071: periodic stock-reconciliation worker knobs. Bound and
/// validated at startup so an invalid value fails closed before traffic is
/// served (same pattern as ReplenishmentOptions).
/// </summary>
public sealed class StockReconciliationOptions
{
    public const string SectionName = "StockReconciliation";

    /// <summary>Interval between reconciliation sweeps.</summary>
    public TimeSpan PollInterval { get; set; } = TimeSpan.FromHours(1);

    public void Validate()
    {
        if (PollInterval <= TimeSpan.Zero)
        {
            throw new InvalidOperationException(
                "StockReconciliation:PollInterval must be greater than zero.");
        }
    }
}
