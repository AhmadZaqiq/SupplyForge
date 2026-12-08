namespace SupplyForge.Inventory.Domain;

/// <summary>
/// Reservation lifecycle states (INV-024). A reservation distinguishes unpicked,
/// partially picked, picked, partially consumed, consumed, released and expired
/// quantities. Only the "active" states contribute to the reserved cache:
/// <see cref="Unpicked"/>, <see cref="PartiallyPicked"/>, <see cref="Picked"/>,
/// <see cref="PartiallyConsumed"/>.
/// </summary>
public enum ReservationStatus
{
    Unpicked = 1,
    PartiallyPicked = 2,
    Picked = 3,
    PartiallyConsumed = 4,
    Consumed = 5,
    Released = 6,
    Expired = 7,
}