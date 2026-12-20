namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// D-14 reservation feature flag. Bound from "Inventory:Reservation" at startup.
/// Default OFF: the D-14 draft code is inert until the owner approves INV-020…026
/// (§14) and accepts the sorted wide-lock acquisition + 1205 whole-TXN retry
/// remediation in the Decision Register.
/// </summary>
public sealed class InventoryReservationOptions
{
    public const string SectionName = "Inventory:Reservation";

    /// <summary>When true, D-14 reservation services are registered and the
    /// backorder allocator runs on stock increases. Default false.</summary>
    public bool Enabled { get; set; } = false;

    public void Validate()
    {
        // No validation needed: a bool is always valid.
    }
}
