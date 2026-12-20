namespace SupplyForge.Inventory.Infrastructure;

/// <summary>
/// Thrown by <see cref="DisabledReservationCommand"/> when D-14 is not approved
/// (Inventory:Reservation:Enabled is false). Callers must not attempt any
/// reservation operation while the flag is OFF.
/// </summary>
public sealed class ReservationDisabledException : InvalidOperationException
{
    public ReservationDisabledException()
        : base("D-14 reservation is not approved. Inventory:Reservation:Enabled is false; " +
               "reservation operations are disabled until owner acceptance of INV-020…026 " +
               "and the sorted wide-lock acquisition + 1205 whole-TXN retry remediation.")
    {
    }
}
