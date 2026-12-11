namespace SupplyForge.Shipping.Domain;

/// <summary>
/// SHP-014 shipment lifecycle statuses. Forward rank: Created → LabelReady →
/// PickedUp → InTransit → OutForDelivery → Delivered. DeliveryFailed and
/// Exception are non-terminal side states; Returned and Cancelled are terminal.
/// </summary>
public enum ShipmentStatus
{
    Created = 0,
    LabelReady = 1,
    PickedUp = 2,
    InTransit = 3,
    OutForDelivery = 4,
    Delivered = 5,
    DeliveryFailed = 6,
    Returned = 7,
    Exception = 8,
    Cancelled = 9,
}
